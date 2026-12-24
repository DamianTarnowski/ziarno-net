using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Budgets;
using Ziarno.Google;
using Ziarno.Pipeline;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Presence of usage and settlement on an Azure recording from November 2026; only the metadata read by the parser is changed, no vectors
/// are invented.
/// </summary>
public sealed class EmbeddingUsageTests
{
    private static readonly EmbeddingRoute Route = new("default", "capture", "OpenAI", "text-embedding-3-large", 1024, 3, false,
        new() { Currency = "USD", InputPerMillion = 1m });

    [Fact]
    public async Task Missing_usage_without_an_SDK_budget_leaves_raw_MEAI_null_and_an_explicit_record_estimate()
    {
        var response = EmbeddingUsageFixture.Response();
        response.Remove("usage");
        await using var server = new FaultyProvider(FaultyReply.Body(response.ToJsonString()));
        using var host = EmbeddingUsageFixture.Host(server);
        Assert.Null(host.GetService<ILlmBudget>());
        using var scope = UsageScope.Begin();
        var result = await host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(EmbeddingUsageFixture.Inputs(), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(result.Usage?.InputTokenCount);
        var record = Assert.Single(scope.Records);
        Assert.Equal(UsageTokenSource.Estimate, record.TokenSource);
        Assert.True(record.InputTokens > 0);
        Assert.True(record.Cost > 0m);
    }

    [Fact]
    public async Task Changing_the_list_in_the_reservation_callback_does_not_change_the_transport_or_the_price()
    {
        var response = EmbeddingUsageFixture.Response();
        response.Remove("usage");
        var original = EmbeddingUsageFixture.Inputs();
        var caller = original.ToList();
        var source = new SinglePassInputs(caller);
        var budget = new EmbeddingUsageBudget { OnReserved = () => caller[0] = new string('x', 5000) };
        await using var server = new FaultyProvider(FaultyReply.Body(response.ToJsonString()));
        using var host = EmbeddingUsageFixture.Host(server, budget);
        using var payer = LlmBudget.For(new("embedding-presence", "caller"));
        using var scope = UsageScope.Begin();
        await host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(source, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, source.Enumerations);
        Assert.Equal(5000, caller[0].Length);
        var sent = JsonNode.Parse(Assert.Single(server.Requests).Body)!["input"]!.AsArray().Select(value => value!.GetValue<string>()).ToArray();
        Assert.Equal(original, sent);
        var record = Assert.Single(scope.Records);
        Assert.Equal(EmbeddingUsageAccounting.Estimate(Route, original), record.InputTokens);
        Assert.Equal(record.Cost, budget.SettledCost);
        Assert.NotNull(budget.Request);
        Assert.Equal(budget.Request.EstimatedCost, record.Cost);
    }

    [Fact]
    public async Task Empty_input_sends_no_HTTP_and_does_not_pretend_to_be_a_provider_measurement()
    {
        await using var server = new FaultyProvider(FaultyReply.Body(EmbeddingUsageFixture.Response().ToJsonString()));
        using var host = EmbeddingUsageFixture.Host(server);
        using var scope = UsageScope.Begin();
        var result = await host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync([], cancellationToken: TestContext.Current.CancellationToken);
        Assert.Empty(result);
        Assert.Empty(server.Requests);
        Assert.Equal(0, result.Usage?.InputTokenCount);
        var record = Assert.Single(scope.Records);
        Assert.Equal(0, record.InputTokens);
        Assert.Equal(0m, record.Cost);
        Assert.Equal(UsageTokenSource.Unknown, record.TokenSource);
    }

    [Theory]
    [InlineData("OpenAI")]
    [InlineData("AzureOpenAI")]
    public async Task Complete_usage_from_a_recording_has_the_provider_source_and_one_cost(string providerType)
    {
        var response = EmbeddingUsageFixture.Response();
        var input = response["usage"]!["prompt_tokens"]!.GetValue<long>();
        await using var server = new FaultyProvider(FaultyReply.Body(response.ToJsonString()));
        var budget = new EmbeddingUsageBudget();
        using var host = EmbeddingUsageFixture.Host(server, budget, providerType);
        using var payer = LlmBudget.For(new("embedding-presence", "caller"));
        using var scope = UsageScope.Begin();
        var result = await host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(EmbeddingUsageFixture.Inputs(), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(3, result.Count);
        Assert.All(result, embedding => Assert.Equal(1024, embedding.Vector.Length));
        Assert.Equal(input, result.Usage?.InputTokenCount);
        var record = Assert.Single(scope.Records);
        Assert.Equal(UsageTokenSource.Provider, record.TokenSource);
        Assert.Equal(input, record.InputTokens);
        Assert.Equal(input / 1_000_000m, record.Cost);
        Assert.Equal(record.Cost, budget.SettledCost);
        Assert.Equal(1, budget.Settlements);
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("array")]
    [InlineData("boolean")]
    [InlineData("prompt-missing")]
    [InlineData("prompt-null")]
    [InlineData("prompt-string")]
    [InlineData("prompt-negative")]
    [InlineData("prompt-fraction")]
    [InlineData("prompt-outside-int64")]
    public async Task Incomplete_or_invalid_usage_neither_invalidates_the_vectors_nor_gives_zero(string mutation)
    {
        var response = EmbeddingUsageFixture.Response();
        switch (mutation)
        {
            case "null": response["usage"] = null; break;
            case "array": response["usage"] = new JsonArray(); break;
            case "boolean": response["usage"] = false; break;
            case "prompt-missing": response["usage"]!.AsObject().Remove("prompt_tokens"); break;
            case "prompt-null": response["usage"]!["prompt_tokens"] = null; break;
            case "prompt-string": response["usage"]!["prompt_tokens"] = "32"; break;
            case "prompt-negative": response["usage"]!["prompt_tokens"] = -1; break;
            case "prompt-fraction": response["usage"]!["prompt_tokens"] = .5m; break;
            case "prompt-outside-int64": response["usage"]!["prompt_tokens"] = JsonNode.Parse("9223372036854775808"); break;
        }
        await using var server = new FaultyProvider(FaultyReply.Body(response.ToJsonString()));
        var budget = new EmbeddingUsageBudget();
        using var host = EmbeddingUsageFixture.Host(server, budget);
        using var payer = LlmBudget.For(new("embedding-presence", "caller"));
        using var scope = UsageScope.Begin();
        var result = await host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(EmbeddingUsageFixture.Inputs(), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(3, result.Count);
        Assert.Null(result.Usage?.InputTokenCount);
        var record = Assert.Single(scope.Records);
        Assert.Equal(UsageTokenSource.Estimate, record.TokenSource);
        Assert.True(record.InputTokens > 0);
        Assert.True(record.Cost > 0m);
        Assert.Equal(record.Cost, budget.SettledCost);
        Assert.Equal(1, budget.Settlements);
    }

    [Fact]
    public async Task Explicit_zero_usage_stays_a_provider_zero()
    {
        var response = EmbeddingUsageFixture.Response();
        response["usage"]!["prompt_tokens"] = 0;
        response["usage"]!["total_tokens"] = 0;
        await using var server = new FaultyProvider(FaultyReply.Body(response.ToJsonString()));
        var budget = new EmbeddingUsageBudget();
        using var host = EmbeddingUsageFixture.Host(server, budget);
        using var payer = LlmBudget.For(new("embedding-presence", "caller"));
        using var scope = UsageScope.Begin();
        var result = await host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(EmbeddingUsageFixture.Inputs(), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, result.Usage?.InputTokenCount);
        var record = Assert.Single(scope.Records);
        Assert.Equal(UsageTokenSource.Provider, record.TokenSource);
        Assert.Equal(0m, record.Cost);
        Assert.Equal(0m, budget.SettledCost);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_usage_in_any_batch_taints_the_aggregate_and_keeps_the_known_minimum(bool missingFirst)
    {
        var full = EmbeddingUsageFixture.Response();
        var missing = EmbeddingUsageFixture.Response();
        missing.Remove("usage");
        var known = full["usage"]!["prompt_tokens"]!.GetValue<long>();
        await using var server = new FaultyProvider(FaultyReply.Body((missingFirst ? missing : full).ToJsonString()),
            FaultyReply.Body((missingFirst ? full : missing).ToJsonString()));
        var budget = new EmbeddingUsageBudget();
        using var host = EmbeddingUsageFixture.Host(server, budget, batchSize: 3);
        using var payer = LlmBudget.For(new("embedding-presence", "caller"));
        using var scope = UsageScope.Begin();
        var inputs = EmbeddingUsageFixture.Inputs().Concat(EmbeddingUsageFixture.Inputs()).ToArray();
        var result = await host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(inputs, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(6, result.Count);
        Assert.Null(result.Usage?.InputTokenCount);
        Assert.Null(result.Usage?.TotalTokenCount);
        Assert.NotNull(result.Usage);
        Assert.NotNull(result.Usage.AdditionalCounts);
        Assert.Equal(known, result.Usage.AdditionalCounts[ZiarnoKeys.EmbeddingProviderInputTokens]);
        var record = Assert.Single(scope.Records);
        Assert.Equal(UsageTokenSource.Estimate, record.TokenSource);
        Assert.Equal(Math.Max(EmbeddingUsageAccounting.Estimate(Route, inputs), known), record.InputTokens);
        Assert.Equal(record.Cost, budget.SettledCost);
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task Complete_batches_are_summed_and_a_missing_total_does_not_remove_the_known_input()
    {
        var response = EmbeddingUsageFixture.Response();
        var known = response["usage"]!["prompt_tokens"]!.GetValue<long>();
        response["usage"]!.AsObject().Remove("total_tokens");
        await using var server = new FaultyProvider(FaultyReply.Body(response.ToJsonString()), FaultyReply.Body(response.ToJsonString()));
        using var host = EmbeddingUsageFixture.Host(server, batchSize: 3);
        using var scope = UsageScope.Begin();
        var inputs = EmbeddingUsageFixture.Inputs().Concat(EmbeddingUsageFixture.Inputs());
        var result = await host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(inputs, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2 * known, result.Usage?.InputTokenCount);
        Assert.Null(result.Usage?.TotalTokenCount);
        var record = Assert.Single(scope.Records);
        Assert.Equal(UsageTokenSource.Provider, record.TokenSource);
        Assert.Equal(2 * known, record.InputTokens);
    }

    [Fact]
    public async Task Overflow_of_the_usage_sum_does_not_turn_a_successful_response_into_an_error_with_zero_settlement()
    {
        var response = EmbeddingUsageFixture.Response();
        response["usage"]!["prompt_tokens"] = long.MaxValue;
        response["usage"]!["total_tokens"] = long.MaxValue;
        await using var server = new FaultyProvider(FaultyReply.Body(response.ToJsonString()), FaultyReply.Body(response.ToJsonString()));
        using var host = EmbeddingUsageFixture.Host(server, batchSize: 3);
        using var scope = UsageScope.Begin();
        var result = await host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(
            EmbeddingUsageFixture.Inputs().Concat(EmbeddingUsageFixture.Inputs()), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(6, result.Count);
        Assert.Null(result.Usage?.InputTokenCount);
        Assert.Null(result.Usage?.TotalTokenCount);
        var record = Assert.Single(scope.Records);
        Assert.Equal(UsageTokenSource.Estimate, record.TokenSource);
        Assert.Equal(long.MaxValue, record.InputTokens);
        Assert.True(record.Cost > 0m);
    }

    [Fact]
    public void Estimate_is_not_below_already_confirmed_tokens_and_does_not_change_raw_MEAI()
    {
        var usage = new UsageDetails { AdditionalCounts = new() { [ZiarnoKeys.EmbeddingProviderInputTokens] = 1000 } };
        var accounting = EmbeddingUsageAccounting.Resolve(Route, usage, 800, 6);
        Assert.Equal(1000, accounting.InputTokens);
        Assert.Equal(UsageTokenSource.Estimate, accounting.TokenSource);
        Assert.Equal(.001m, accounting.Cost);
        Assert.Null(usage.InputTokenCount);
        Assert.Null(usage.TotalTokenCount);
    }

    [Fact]
    public void Default_history_and_other_providers_do_not_get_an_unconfirmed_provider_source()
    {
        var record = new LlmUsageRecord { Task = "t", Model = "m", Provider = "p" };
        Assert.Equal(UsageTokenSource.Unknown, record.TokenSource);
        var unknown = EmbeddingUsageAccounting.Resolve(Route with { ProviderType = "WlasnyDostawca" }, new UsageDetails { InputTokenCount = 32 }, 99, 3);
        Assert.Equal(UsageTokenSource.Unknown, unknown.TokenSource);
        Assert.Equal(32, unknown.InputTokens);

        // Vertex, the Gemini API and Ollama report the token count like OpenAI: Provider when complete, an estimate without it.
        foreach (var type in new[] { "Vertex", "GeminiApi", "Ollama" })
        {
            Assert.Equal((UsageTokenSource.Provider, 32L), Pick(EmbeddingUsageAccounting.Resolve(Route with { ProviderType = type }, new UsageDetails { InputTokenCount = 32 }, 99, 3)));
            Assert.Equal((UsageTokenSource.Estimate, 99L), Pick(EmbeddingUsageAccounting.Resolve(Route with { ProviderType = type }, new UsageDetails(), 99, 3)));
        }

        static (UsageTokenSource, long) Pick(EmbeddingAccounting accounting) => (accounting.TokenSource, accounting.InputTokens);
    }

    private sealed class SinglePassInputs(IEnumerable<string> values) : IEnumerable<string>
    {
        private int _enumerations;
        public int Enumerations => Volatile.Read(ref _enumerations);
        public IEnumerator<string> GetEnumerator()
        {
            if (Interlocked.Increment(ref _enumerations) != 1) throw new InvalidOperationException("The source may be read only once.");
            return values.GetEnumerator();
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>An error in the second batch does not make you pay for the first one again: the retry sends only the missing texts and the usage is complete.</summary>
    [Theory]
    [InlineData("OpenAI")]
    [InlineData("GeminiApi")]
    public async Task A_retry_sends_only_the_texts_without_a_vector(string type)
    {
        // Recordings of real responses: Azure for 3 texts, and Vertex for one text, rewritten into the shape of a Gemini API batch.
        var google = type == "GeminiApi";
        var recorded = google ? GeminiBatch() : EmbeddingUsageFixture.Response();
        var perBatch = (google ? recorded["usageMetadata"]!["promptTokenCount"] : recorded["usage"]!["prompt_tokens"])!.GetValue<long>();
        var ok = FaultyReply.Body(recorded.ToJsonString());

        // Google batches are sent in parallel; the delayed error gives the other batch time to answer.
        await using var server = new FaultyProvider(ok, FaultyReply.ServerError(503).After(TimeSpan.FromMilliseconds(300)), ok);
        var budget = new EmbeddingUsageBudget();
        var services = new ServiceCollection();
        services.AddZiarno(options =>
        {
            options.Retry.MaxRetries = 1;
            options.Retry.BaseDelayMs = 1;
            options.Providers["p"] = new() { Type = type, ApiKey = "offline-fixture", Endpoint = server.Url + (google ? "v1beta" : "v1") };
            options.Embeddings["default"] = new() { Provider = "p", Model = google ? "gemini-embedding-2" : "text-embedding-3-large",
                Dimensions = google ? 3 : 1024, BatchSize = 3, Pricing = new() { Currency = "USD", InputPerMillion = 1m } };
        }).AddOpenAI().AddGoogle();
        services.AddSingleton<ILlmBudget>(budget);
        using var host = services.BuildServiceProvider();
        using var payer = LlmBudget.For(new("embedding-retry", "caller"));
        using var scope = UsageScope.Begin();
        string[] inputs = ["one", "two", "three", "four", "five", "six"];

        var result = await host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(inputs, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(3, server.Requests.Count);   // 4 would mean that both batches were sent again
        var bodies = server.Requests.Select(r => r.Body).ToList();
        Assert.Contains(bodies[2], bodies.Take(2));
        Assert.NotEqual(bodies[0], bodies[1]);
        Assert.Equal(6, result.Count);
        Assert.All(result, v => Assert.Equal(google ? 3 : 1024, v.Vector.Length));
        Assert.Equal(result[0].Vector.ToArray(), result[3].Vector.ToArray());
        var record = Assert.Single(scope.Records);
        Assert.Equal((UsageTokenSource.Provider, 2 * perBatch), (record.TokenSource, record.InputTokens));
        Assert.Equal(record.Cost, budget.SettledCost);
        Assert.Equal(2 * perBatch, result.Usage!.InputTokenCount);

        static JsonObject GeminiBatch()
        {
            var one = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "vertex-embed-content.json")))!.AsObject();
            float[] values = [.. one["embedding"]!["values"]!.AsArray().Take(3).Select(v => v!.GetValue<float>())];
            return new JsonObject
            {
                ["embeddings"] = new JsonArray([.. Enumerable.Range(0, 3).Select(_ => new JsonObject { ["values"] = new JsonArray([.. values.Select(v => (JsonNode)v)]) })]),
                ["usageMetadata"] = one["usageMetadata"]!.DeepClone(),
            };
        }
    }

    /// <summary>Retries are counted from the last progress: three errors along the way do not stop a long document, two in a row without progress do.</summary>
    [Fact]
    public async Task Progress_between_errors_resets_the_retry_counter()
    {
        var ok = FaultyReply.Body(EmbeddingUsageFixture.Response().ToJsonString());   // Azure recording for 3 texts
        var down = FaultyReply.ServerError(503);
        string[] inputs = [.. Enumerable.Range(1, 12).Select(i => $"text {i}")];

        await using var bumpy = new FaultyProvider(ok, down, ok, down, ok, down, ok);
        using (var host = Host(bumpy))
        {
            var result = await host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(inputs, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal((12, 7), (result.Count, bumpy.Requests.Count));
        }

        await using var stuck = new FaultyProvider(ok, down, down, ok);
        using (var host = Host(stuck))
        {
            await Assert.ThrowsAsync<LlmException>(() =>
                host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(inputs, cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(3, stuck.Requests.Count);
        }

        static ServiceProvider Host(FaultyProvider server)
        {
            var services = new ServiceCollection();
            services.AddZiarno(options =>
            {
                options.Retry.MaxRetries = 1;
                options.Retry.BaseDelayMs = 1;
                options.Providers["p"] = new() { Type = "OpenAI", ApiKey = "offline-fixture", Endpoint = server.Url + "v1" };
                options.Embeddings["default"] = new() { Provider = "p", Model = "text-embedding-3-large", Dimensions = 1024, BatchSize = 3 };
            }).AddOpenAI();
            return services.BuildServiceProvider();
        }
    }

    /// <summary>Without further retries the error returns to the application without vectors inside, because they would end up in the log.</summary>
    [Fact]
    public async Task Error_after_the_last_retry_carries_no_vectors()
    {
        await using var server = new FaultyProvider(FaultyReply.Body(EmbeddingUsageFixture.Response().ToJsonString()), FaultyReply.ServerError(503));
        using var host = EmbeddingUsageFixture.Host(server, batchSize: 3);

        var error = await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Embeddings()
            .GenerateAsync(["1", "2", "3", "4"], cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(error.Data);
    }

    [Fact]
    public async Task Model_given_by_the_caller_does_not_replace_the_configured_one()
    {
        await using var server = new FaultyProvider(FaultyReply.Body(EmbeddingUsageFixture.Response().ToJsonString()));
        using var host = EmbeddingUsageFixture.Host(server);
        using var scope = UsageScope.Begin();
        var options = new EmbeddingGenerationOptions { ModelId = "text-embedding-3-small", Dimensions = 1024 };

        await host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(EmbeddingUsageFixture.Inputs(), options, TestContext.Current.CancellationToken);

        Assert.Equal("text-embedding-3-large", (string?)JsonNode.Parse(Assert.Single(server.Requests).Body)!["model"]);
        Assert.Equal("text-embedding-3-small", options.ModelId);   // the caller's object is not changed
        Assert.True(Assert.Single(scope.Records).Cost > 0m);
    }

    /// <summary>Without usage confirmed by the provider the cost of a failed call is unknown, so it settles zero and writes no record.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_call_without_confirmed_usage_settles_zero(bool finishedBatch)
    {
        var recorded = EmbeddingUsageFixture.Response();
        recorded.Remove("usage");
        await using var server = finishedBatch
            ? new FaultyProvider(FaultyReply.Body(recorded.ToJsonString()), FaultyReply.ServerError(503))
            : new FaultyProvider(FaultyReply.ServerError(503));
        var budget = new EmbeddingUsageBudget();
        using var host = EmbeddingUsageFixture.Host(server, budget, batchSize: 3);
        using var payer = LlmBudget.For(new("embedding-failure", "caller"));
        using var scope = UsageScope.Begin();

        await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Embeddings()
            .GenerateAsync(["1", "2", "3", "4"], cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(scope.Records);
        Assert.Equal((0m, 1), (budget.SettledCost, budget.Settlements));
    }

    /// <summary>The finished batches are paid for even when the application gets no vectors: an error or a cancellation settles them.</summary>
    [Theory]
    [InlineData("error")]
    [InlineData("cancel-request")]
    [InlineData("cancel-pause")]
    public async Task Finished_batches_of_a_failed_call_have_a_record_and_are_settled(string end)
    {
        var recorded = EmbeddingUsageFixture.Response();   // Azure recording for 3 texts
        var perBatch = recorded["usage"]!["prompt_tokens"]!.GetValue<long>();
        await using var server = new FaultyProvider(FaultyReply.Body(recorded.ToJsonString()),
            end == "cancel-request" ? FaultyReply.Silent() : FaultyReply.ServerError(503));
        var budget = new EmbeddingUsageBudget();
        var services = new ServiceCollection();
        services.AddZiarno(options =>
        {
            options.Retry.MaxRetries = end == "cancel-pause" ? 1 : 0;
            options.Retry.BaseDelayMs = options.Retry.MaxDelayMs = 60_000;
            options.Providers["p"] = new() { Type = "OpenAI", ApiKey = "offline-fixture", Endpoint = server.Url + "v1" };
            options.Embeddings["default"] = new() { Provider = "p", Model = "text-embedding-3-large", Dimensions = 1024, BatchSize = 3,
                Pricing = new() { Currency = "USD", InputPerMillion = 1m } };
        }).AddOpenAI();
        services.AddSingleton<ILlmBudget>(budget);
        using var host = services.BuildServiceProvider();
        using var payer = LlmBudget.For(new("embedding-failure", "caller"));
        using var scope = UsageScope.Begin();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var call = host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(["1", "2", "3", "4", "5", "6"], cancellationToken: cancel.Token);
        if (end != "error")
        {
            await server.WaitForRequestsAsync(2, cancellationToken: TestContext.Current.CancellationToken);
            await Task.Delay(300, TestContext.Current.CancellationToken);
            await cancel.CancelAsync();
        }

        var error = await Assert.ThrowsAnyAsync<Exception>(() => call);

        Assert.Equal(end == "error", error is LlmException);
        Assert.Empty(error.Data);
        var record = Assert.Single(scope.Records);
        Assert.Equal(("abandoned", false, perBatch, UsageTokenSource.Provider), (record.Operation, record.Success, record.InputTokens, record.TokenSource));
        Assert.Equal(perBatch / 1_000_000m, record.Cost);
        Assert.Equal(record.Cost, budget.SettledCost);
    }
}
