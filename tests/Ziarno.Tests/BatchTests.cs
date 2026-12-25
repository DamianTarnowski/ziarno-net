using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Ziarno.Activities;
using Ziarno.Audit;
using Ziarno.Batch;
using Ziarno.Budgets;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>
/// Batch API without a network: batch pricing, the durable identifier, request validation, providers without a Batch API, a batch line =
/// the body of a regular call (a real chat client and batch client against a local socket server), and the whole flow on recordings of
/// real OpenAI and Anthropic responses (submission, state, results with an error of a single request, usage records at the batch
/// rate, budget, payer from the identifier) and HTTP errors of the batch API.
/// </summary>
public sealed class BatchTests : IDisposable
{
    private static readonly ModelPricing Pricing = new()
    {
        InputPerMillion = 1m, CachedInputPerMillion = 0.1m, CacheWriteInputPerMillion = 1.25m, OutputPerMillion = 5m,
    };

    private readonly List<RouteServer> _servers = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _servers.ForEach(s => s.Dispose());

    [Fact]
    public void Batch_pricing_is_half_of_every_rate_including_cache_and_long_context()
    {
        var pricing = new ModelPricing
        {
            InputPerMillion = 0.10m, CachedInputPerMillion = 0.01m, CacheWriteInputPerMillion = 0.125m, OutputPerMillion = 0.50m,
            LongContextThresholdTokens = 100_000, LongContextInputPerMillion = 0.50m, LongContextCachedInputPerMillion = 0.05m,
            LongContextCacheWriteInputPerMillion = 0.625m, LongContextOutputPerMillion = 2.50m,
        };

        // Short context with cache reads and writes.
        var shortUsage = new UsageDetails
        {
            InputTokenCount = 10_000, CachedInputTokenCount = 4_000, OutputTokenCount = 1_000,
            AdditionalCounts = new() { [ZiarnoKeys.CacheWriteTokens] = 3_000 },
        };
        Assert.Equal(0.5m, pricing.BatchRate);
        Assert.Equal(((3_000 * 0.10m) + (4_000 * 0.01m) + (3_000 * 0.125m) + (1_000 * 0.50m)) / 1_000_000m / 2, pricing.CalculateBatch(shortUsage));

        // Long context (Haiku 5.5 above 100k): 0.25 / 1.25 in a batch, half of the long-context rates (Anthropic price list).
        var longUsage = new UsageDetails { InputTokenCount = 120_000, OutputTokenCount = 2_000 };
        Assert.Equal(((120_000 * 0.25m) + (2_000 * 1.25m)) / 1_000_000m, pricing.CalculateBatch(longUsage));

        pricing.BatchMultiplier = 0.75m;
        Assert.Equal(pricing.Calculate(longUsage) * 0.75m, pricing.CalculateBatch(longUsage));
        Assert.Equal(0m, pricing.CalculateBatch(null));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-0.5)]
    [InlineData(1.5)]
    public void Batch_multiplier_out_of_range_stops_startup(double multiplier)
    {
        var errors = new List<string>();
        new ModelPricing { InputPerMillion = 1, OutputPerMillion = 2, BatchMultiplier = (decimal)multiplier }.Validate("Models:m:Pricing", errors);
        Assert.Contains(errors, e => e.Contains("BatchMultiplier", StringComparison.Ordinal));
    }

    [Fact]
    public void Batch_identifier_carries_the_task_model_and_payer()
    {
        var handle = new BatchHandle("kontekst", "haiku", "msgbatch_01HkcTjaV5uDC8jWR4ZsDV8d", new BudgetSubject("Firma: Żółw/sp. z o.o.", "jan@example.com"));
        var text = handle.ToString();
        Assert.StartsWith("zb1:kontekst:haiku:msgbatch_01HkcTjaV5uDC8jWR4ZsDV8d:", text, StringComparison.Ordinal);
        Assert.Equal(handle, BatchHandle.Parse(text));
        Assert.Equal(new BatchHandle("t", "m", "batch_1", null), BatchHandle.Parse("zb1:t:m:batch_1"));
        Assert.Equal(new BudgetSubject("firma"), BatchHandle.Parse(new BatchHandle("t", "m", "b", new BudgetSubject("firma")).ToString()).Payer);

        foreach (var bad in new[] { "batch_123", "zb1:t:m", "zb2:t:m:b", "zb1::m:b", "zb1:t:m:b:!!!:x:y" })
        {
            Assert.Throws<ArgumentException>(() => BatchHandle.Parse(bad));
        }
    }

    [Fact]
    public void Batch_identifier_accepts_a_colon_in_any_name()
    {
        var handle = new BatchHandle("invoices: monthly", "eu:luna", "projects/1/batches:7", new BudgetSubject("company", "jan") { Scope = "case-7" });
        Assert.Equal(handle, BatchHandle.Parse(handle.ToString()));
        Assert.Equal(handle with { Payer = null }, BatchHandle.Parse((handle with { Payer = null }).ToString()));
    }

    [Theory]
    [InlineData("jan")]
    [InlineData(null)]
    public void Batch_identifier_carries_the_cost_scope(string? user)
    {
        var handle = new BatchHandle("t", "m", "batch_1", new BudgetSubject("kancelaria", user) { Scope = "sprawa: 77/ż" });
        Assert.Equal(handle, BatchHandle.Parse(handle.ToString()));
    }

    /// <summary>Handles saved before the cost scope was added: without a payer, with a tenant, with a tenant and a user.</summary>
    [Fact]
    public void Older_batch_identifiers_are_read_unchanged()
    {
        Assert.Null(BatchHandle.Parse("zb1:t:m:batch_1").Payer);
        Assert.Equal(new BudgetSubject("firma"), BatchHandle.Parse("zb1:t:m:batch_1:ZmlybWE").Payer);
        Assert.Equal(new BudgetSubject("firma", "jan"), BatchHandle.Parse("zb1:t:m:batch_1:ZmlybWE:amFu").Payer);
        Assert.Equal("zb1:t:m:batch_1:ZmlybWE:amFu", new BatchHandle("t", "m", "batch_1", new BudgetSubject("firma", "jan")).ToString());
        Assert.Throws<ArgumentException>(() => BatchHandle.Parse("zb1:t:m:batch_1:ZmlybWE:amFu:amFu:amFu"));
    }

    /// <summary>The cost of a collected batch is charged both to the tenant and to the matter it was sent from, also when the scope is required.</summary>
    [Fact]
    public async Task Batch_cost_reaches_the_budget_of_the_matter_from_the_identifier()
    {
        var tenant = new InMemoryLlmBudget(new BudgetLimits());
        var matter = new InMemoryLlmBudget(new BudgetLimits());
        await using var server = new Ziarno.Testing.FaultyProvider(BatchUsageReplay.Script("openai", BatchUsageReplay.Rows("openai")));
        await using var host = BatchUsageReplay.Host(server, "openai",
            new CompositeLlmBudget([BudgetTier.PassThrough("firma", tenant), BudgetTier.ForScope("sprawa", matter, requireScope: true)]));
        var handle = BatchHandle.Parse(BatchUsageReplay.Handle("openai")) with
        {
            Payer = new BudgetSubject(BatchUsageReplay.Tenant, BatchUsageReplay.Actor) { Scope = "sprawa-77" },
        };

        var results = await host.GetRequiredService<IZiarno>().Batch("partia").GetResultsAsync(handle.ToString(), cancellationToken: Ct);

        var cost = results.Items.Sum(i => i.Cost ?? 0m);
        Assert.True(cost > 0m);
        Assert.Equal(cost, tenant.Spent(BatchUsageReplay.Tenant).ThisMonth);
        Assert.Equal(cost, matter.Spent(BudgetTier.EncodeScopeTenant(BatchUsageReplay.Tenant, "sprawa-77")).ThisMonth);
    }

    [Fact]
    public void Requests_are_validated_before_sending()
    {
        BatchRequest Ok(string id) => new(id, "pytanie");
        ZiarnoBatch.Validate([Ok("a"), Ok("B-2_c"), Ok(new string('x', 64))], 10);
        Assert.Throws<ArgumentException>(() => ZiarnoBatch.Validate([], 10));
        Assert.Throws<ArgumentException>(() => ZiarnoBatch.Validate([Ok("a"), Ok("b"), Ok("c")], 2));
        Assert.Throws<ArgumentException>(() => ZiarnoBatch.Validate([Ok("a"), Ok("a")], 10));
        foreach (var id in new[] { "", "ze spacją", "ąę", "a:b", new string('x', 65) })
        {
            Assert.Throws<ArgumentException>(() => ZiarnoBatch.Validate([Ok(id)], 10));
        }

        Assert.Throws<ArgumentException>(() => ZiarnoBatch.Validate([new BatchRequest("a", [])], 10));
    }

    [Theory]
    [InlineData("AzureOpenAI", "Global Batch")]
    [InlineData("Vertex", "has no Batch API")]
    [InlineData("Ollama", "has no Batch API")]
    public void Provider_without_a_Batch_API_gives_NotSupported_when_the_client_is_created(string type, string reason)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["p"] = new() { Type = type, Endpoint = "https://zasob.openai.azure.com", ApiKey = "k", Settings = { ["CredentialsPath"] = "nie-ma.json" } };
            o.Models["m"] = new() { Provider = "p", Model = "model" };
            o.Tasks["t"] = new() { Model = "m" };
            o.FailOnMissingCredentials = false;
        }).AddOpenAI().AddGoogle().AddOllama();
        using var host = services.BuildServiceProvider();
        var ai = host.GetRequiredService<IZiarno>();
        var error = Assert.Throws<NotSupportedException>(() => ai.Batch("t"));
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
        Assert.Contains("'t'", error.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => ai.Batch("nie-ma-takiego"));
    }

    [Fact]
    public void Pinned_LiteLLM_routes_reject_batches_before_sending()
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["p"] = new() { Type = "OpenAI", Endpoint = "https://gateway.example/v1", ApiKey = "k", Settings = { ["LiteLlmResponsesRevision"] = "r1" } };
            o.Models["m"] = new() { Provider = "p", Model = "gpt-6-luna" };
            o.Tasks["t"] = new() { Model = "m" };
        }).AddOpenAI();
        using var host = services.BuildServiceProvider();

        var error = Assert.Throws<NotSupportedException>(() => host.GetRequiredService<IZiarno>().Batch("t"));

        Assert.Contains("LiteLlmResponsesRevision", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Missing_key_of_the_batch_provider_is_a_not_configured_error()
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["anthropic"] = new() { Type = "Anthropic" };
            o.Models["haiku"] = new() { Provider = "anthropic", Model = "claude-haiku-5-5" };
            o.Tasks["t"] = new() { Model = "haiku" };
            o.FailOnMissingCredentials = false;
        }).AddAnthropic();
        using var host = services.BuildServiceProvider();
        var error = Assert.Throws<LlmException>(() => host.GetRequiredService<IZiarno>().Batch("t"));
        Assert.Equal((LlmErrorKind.Unauthorized, "missing_credentials"), (error.Kind, error.ProviderCode));
    }

    [Fact]
    public async Task OpenAI_batch_line_is_the_body_of_a_regular_task_call()
    {
        var server = Server((method, path, _) => path switch
        {
            "/v1/responses" => Reply.Fixture("responses-cache-write.json"),
            "/v1/files" => Reply.Json("""{"id":"file-test","object":"file","purpose":"batch"}"""),
            "/v1/batches" => Reply.Fixture("batch-openai-created.json"),
            _ => Reply.NotFound,
        });
        await using var host = OpenAIHost(server);
        var ai = host.GetRequiredService<IZiarno>();
        var options = new ChatOptions { Instructions = "Odpowiadaj krótko.", MaxOutputTokens = 100, Reasoning = new() { Effort = ReasoningEffort.None } };
        await ai.Chat("t").GetResponseAsync("Podaj stolicę Polski.", options, Ct);
        await ai.Batch("t").SubmitAsync([new BatchRequest("a", "Podaj stolicę Polski.", options)], Ct);

        var chat = JsonNode.Parse(server.Body("/v1/responses"))!;
        var upload = server.Body("/v1/files");
        var line = JsonNode.Parse(upload.Split('\n').Single(l => l.StartsWith('{')))!;
        Assert.Equal("a", line["custom_id"]!.GetValue<string>());
        Assert.Equal(("POST", "/v1/responses"), (line["method"]!.GetValue<string>(), line["url"]!.GetValue<string>()));
        Assert.True(JsonNode.DeepEquals(chat, line["body"]), $"chat: {chat}\nbatch: {line["body"]}");
        Assert.Contains("name=purpose", upload, StringComparison.Ordinal);
        Assert.Contains("batch", upload, StringComparison.Ordinal);

        // Reasoning raised to the model's minimum and task instructions placed before the call instructions, as in chat.
        Assert.Equal("low", chat["reasoning"]!["effort"]!.GetValue<string>());
        Assert.StartsWith("Instrukcje zadania.", chat["instructions"]!.GetValue<string>(), StringComparison.Ordinal);
        var created = JsonNode.Parse(server.Body("/v1/batches"))!;
        Assert.Equal(("file-test", "/v1/responses", "24h", "t"), (
            created["input_file_id"]!.GetValue<string>(), created["endpoint"]!.GetValue<string>(), created["completion_window"]!.GetValue<string>(),
            created["metadata"]!["ziarno_task"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Anthropic_batch_params_are_the_body_of_a_regular_call_without_streaming_and_fallback()
    {
        var server = Server((method, path, _) => path switch
        {
            "/v1/messages" => Reply.Fixture("anthropic-web-search.json"),
            "/v1/messages/batches" => Reply.Fixture("batch-anthropic-created.json"),
            _ => Reply.NotFound,
        });
        await using var host = AnthropicHost(server, "claude-opus-5-5");
        var ai = host.GetRequiredService<IZiarno>();
        var options = new ChatOptions { MaxOutputTokens = 100 };
        await ai.Chat("t").GetResponseAsync("Podaj stolicę Polski.", options, Ct);
        await ai.Batch("t").SubmitAsync([new BatchRequest("a", "Podaj stolicę Polski.", options)], Ct);

        var chat = JsonNode.Parse(server.Body("/v1/messages"))!.AsObject();
        var request = JsonNode.Parse(server.Body("/v1/messages/batches"))!["requests"]!.AsArray().Single()!;
        Assert.Equal("a", request["custom_id"]!.GetValue<string>());

        // Opus 5.5 has a server-side fallback that batches reject, so the only difference from chat is the missing "fallbacks".
        Assert.Equal("default", chat["fallbacks"]!.GetValue<string>());
        chat.Remove("fallbacks");
        Assert.True(JsonNode.DeepEquals(chat, request["params"]), $"chat: {chat}\nbatch: {request["params"]}");
        Assert.False(request["params"]!.AsObject().ContainsKey("stream"));
    }

    [Theory]
    [InlineData(429, LlmErrorKind.RateLimited)]
    [InlineData(500, LlmErrorKind.ServerError)]
    [InlineData(401, LlmErrorKind.Unauthorized)]
    public async Task HTTP_error_of_the_batch_API_becomes_an_LlmException_with_a_kind(int status, LlmErrorKind kind)
    {
        var server = Server((_, _, _) => new Reply(status, "application/json",
            """{"error":{"message":"odrzucone (test)","type":"requests","code":"rate_limit_exceeded"}}""", "Retry-After: 7\r\n"));
        await using var host = OpenAIHost(server);
        var error = await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Batch("t").SubmitAsync([new BatchRequest("a", "x")], Ct));
        Assert.Equal(kind, error.Kind);
        Assert.Equal(status, error.StatusCode);
        if (status == 429)
        {
            Assert.Equal(TimeSpan.FromSeconds(7), error.RetryAfter);
        }
    }

    [Fact]
    public async Task Dropped_connection_while_sending_is_Unavailable()
    {
        var server = Server((_, _, _) => Reply.Drop);
        await using var host = OpenAIHost(server);
        var error = await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Batch("t").SubmitAsync([new BatchRequest("a", "x")], Ct));
        Assert.Equal(LlmErrorKind.Unavailable, error.Kind);
    }

    [Fact]
    public async Task Budget_rejects_a_batch_above_the_limit_before_sending_and_requires_a_payer()
    {
        var server = Server((_, _, _) => Reply.NotFound);
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 0.000001m));
        await using var host = OpenAIHost(server, services =>
        {
            services.AddSingleton<ILlmBudget>(budget);
            services.AddSingleton(new BudgetOptions { RequireSubject = true });
        });
        var batch = host.GetRequiredService<IZiarno>().Batch("t");
        await Assert.ThrowsAsync<InvalidOperationException>(() => batch.SubmitAsync([new BatchRequest("a", "x")], Ct));
        using (LlmBudget.For(new BudgetSubject("firma-a")))
        {
            var error = await Assert.ThrowsAsync<LlmException>(() => batch.SubmitAsync([new BatchRequest("a", new string('x', 3000))], Ct));
            Assert.Equal(LlmErrorKind.BudgetExceeded, error.Kind);
        }

        Assert.Empty(server.Requests);   // nothing was sent to the provider
        Assert.Equal(0m, budget.Spent("firma-a").Today);   // the check leaves no reservation
    }

    /// <summary>The batch is paid for: a budget failure at collection does not take the results away, and a retry after an exception would record the cost twice.</summary>
    [Fact]
    public async Task Budget_failure_at_batch_collection_returns_the_results_and_writes_the_records_once()
    {
        var server = Server((method, path, _) => (method, path) switch
        {
            ("GET", "/v1/batches/" + OpenAIBatchId) => Reply.Fixture("batch-openai-completed.json"),
            ("GET", "/v1/files/file-BdTeKt9TrzmjCGcwq6HNWL/content") => Reply.Fixture("batch-openai-output.jsonl"),
            ("GET", "/v1/files/file-8GjXoKKTQCDW3mA6pEg2rk/content") => Reply.Fixture("batch-openai-errors.jsonl"),
            _ => Reply.NotFound,
        });
        var sink = new Collector();
        await using var host = OpenAIHost(server, services =>
        {
            services.AddSingleton<ILlmBudget>(new BrokenBudget());
            services.AddSingleton<ILlmUsageSink>(sink);
        });

        var handle = new BatchHandle("t", "luna", OpenAIBatchId, new BudgetSubject("firma-b")).ToString();
        var results = await host.GetRequiredService<IZiarno>().Batch("t").GetResultsAsync(handle, cancellationToken: Ct);

        Assert.Equal((3, 1), (results.Succeeded, results.Failed));
        Assert.Equal("Warszawa", results.Text("stolica"));
        Assert.True(results.Cost > 0);
        Assert.Equal(4, sink.Records.Count);
        Assert.Equal(results.Cost, sink.Records.Sum(r => r.Cost ?? 0));
    }

    /// <summary>
    /// A batch sent without a payer does not charge the company that collects the results: neither its budget nor its records. The payer in the handle always pays.
    /// </summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData("nadawca", false)]
    [InlineData("nadawca", true)]
    public async Task Results_of_a_batch_do_not_charge_the_default_payer_of_whoever_collects_them(string? sender, bool inScope)
    {
        var server = Server((method, path, _) => (method, path) switch
        {
            ("GET", "/v1/batches/" + OpenAIBatchId) => Reply.Fixture("batch-openai-completed.json"),
            ("GET", "/v1/files/file-BdTeKt9TrzmjCGcwq6HNWL/content") => Reply.Fixture("batch-openai-output.jsonl"),
            ("GET", "/v1/files/file-8GjXoKKTQCDW3mA6pEg2rk/content") => Reply.Fixture("batch-openai-errors.jsonl"),
            _ => Reply.NotFound,
        });
        var sink = new Collector();
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m));
        await using var host = OpenAIHost(server, services =>
        {
            services.AddSingleton<ILlmBudget>(budget);
            services.AddSingleton<ILlmUsageSink>(sink);
            services.AddSingleton(new BudgetOptions { DefaultSubject = new BudgetSubject("odbiorca") });
        });
        var id = new BatchHandle("t", "luna", OpenAIBatchId, sender is null ? null : new BudgetSubject(sender)).ToString();

        BatchResults result;
        using (inScope ? LlmBudget.For(new BudgetSubject("odbiorca")) : null)
        {
            result = await host.GetRequiredService<IZiarno>().Batch("t").GetResultsAsync(id, cancellationToken: Ct);
        }

        var cost = result.Items.Sum(i => i.Cost ?? 0m);
        Assert.True(cost > 0m);
        Assert.NotEmpty(sink.Records);
        Assert.All(sink.Records, r => Assert.Equal(sender, r.Tenant));
        Assert.Equal(0m, budget.Spent("odbiorca").Today);
        Assert.Equal(sender is null ? 0m : cost, budget.Spent("nadawca").Today);
    }

    /// <summary>The batch is paid for, so a limit used up in the meantime (of the day, of one user, of a missing cost scope) does not keep it out of the counters.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Collected_batch_is_charged_also_when_a_limit_is_used_up(bool composite)
    {
        var inner = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 1m, TenantMonthly: 100m));
        await inner.SettleAsync(await inner.ReserveAsync(new(new(BatchUsageReplay.Tenant), "t", "m", 1m, "USD"), Ct), 1m, Ct);
        ILlmBudget budget = composite
            ? new CompositeLlmBudget([BudgetTier.ForScope("matter", new InMemoryLlmBudget(new()), requireScope: true), BudgetTier.PassThrough("tenant", inner)])
            : inner;
        await using var server = new Ziarno.Testing.FaultyProvider(BatchUsageReplay.Script("openai", BatchUsageReplay.Rows("openai")));
        await using var host = BatchUsageReplay.Host(server, "openai", budget);

        var results = await host.GetRequiredService<IZiarno>().Batch("partia").GetResultsAsync(BatchUsageReplay.Handle("openai"), cancellationToken: Ct);

        var cost = results.Items.Sum(i => i.Cost ?? 0m);
        Assert.True(cost > 0m);
        Assert.Equal((1m + cost, 1m + cost), inner.Spent(BatchUsageReplay.Tenant));
        await Assert.ThrowsAsync<LlmException>(async () => await inner.ReserveAsync(new(new(BatchUsageReplay.Tenant), "t", "m", 0m, "USD"), Ct));
    }

    /// <summary>A batch sent without a payer has none at collection either: it is not billed to whoever happens to collect it.</summary>
    [Fact]
    public async Task Batch_sent_without_a_payer_is_not_billed_to_the_one_who_collects_it()
    {
        var server = Server((method, path, _) => (method, path) switch
        {
            ("GET", "/v1/batches/" + OpenAIBatchId) => Reply.Fixture("batch-openai-completed.json"),
            ("GET", "/v1/files/file-BdTeKt9TrzmjCGcwq6HNWL/content") => Reply.Fixture("batch-openai-output.jsonl"),
            ("GET", "/v1/files/file-8GjXoKKTQCDW3mA6pEg2rk/content") => Reply.Fixture("batch-openai-errors.jsonl"),
            _ => Reply.NotFound,
        });
        var sink = new Collector();
        var log = new PricingDriftTests.WarningLog();
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m));
        await using var host = OpenAIHost(server, services =>
        {
            services.AddSingleton<ILlmBudget>(budget);
            services.AddSingleton<ILlmUsageSink>(sink);
            services.AddLogging(b => b.AddProvider(log));
        });

        using var collector = LlmBudget.For(new BudgetSubject("firma-b", "jan"));
        await host.GetRequiredService<IZiarno>().Batch("t").GetResultsAsync("zb1:t:luna:" + OpenAIBatchId, cancellationToken: Ct);

        Assert.All(sink.Records, r => Assert.Equal((null, null), (r.Tenant, r.User)));
        Assert.Equal(0m, budget.Spent("firma-b").Today);
        Assert.Single(log.Messages, w => w.Contains("no payer", StringComparison.Ordinal));   // the cost is in no counter, so the log says so once
    }

    /// <summary>A paid batch priced in another currency than the counter: the results arrive and the counter keeps its own currency.</summary>
    [Fact]
    public async Task Batch_paid_in_another_currency_returns_the_results_and_does_not_change_the_counter()
    {
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m));
        var spent = new BudgetRequest(new BudgetSubject(BatchUsageReplay.Tenant), "t", "m", 9m, "PLN");
        await budget.SettleAsync(await budget.ReserveAsync(spent, Ct), 9m, Ct);
        await using var server = new Ziarno.Testing.FaultyProvider(BatchUsageReplay.Script("openai", BatchUsageReplay.Rows("openai")));
        await using var host = BatchUsageReplay.Host(server, "openai", budget);

        var results = await host.GetRequiredService<IZiarno>().Batch("partia").GetResultsAsync(BatchUsageReplay.Handle("openai"), cancellationToken: Ct);

        Assert.True(results.Succeeded > 0);
        Assert.True(results.Items.Sum(i => i.Cost ?? 0m) > 0m);
        Assert.Equal((9m, 9m), budget.Spent(BatchUsageReplay.Tenant));
        Assert.Equal(results.Items.Sum(i => i.Cost ?? 0m), budget.Spent(BatchUsageReplay.Tenant, null, "USD").Today);
    }

    /// <summary>The budget database is unavailable: an ordinary exception, not a refusal because of a limit.</summary>
    private sealed class BrokenBudget : ILlmBudget
    {
        public ValueTask<BudgetReservation> ReserveAsync(BudgetRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("database is locked");

        public ValueTask SettleAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private const string AnthropicBatchId = "msgbatch_01QCQQSGTzxHkzp4UKNK3Xpq";

    // Haiku 5.5 pricing; the cost from the recording is comparable with a live measurement.
    private static readonly ModelPricing Haiku = new()
    {
        InputPerMillion = 0.10m, CachedInputPerMillion = 0.01m, CacheWriteInputPerMillion = 0.125m, OutputPerMillion = 0.50m,
    };

    [Fact]
    public void Anthropic_batch_state_from_recordings()
    {
        var created = Anthropic.AnthropicBatchProvider.Parse(JsonNode.Parse(Fixture("batch-anthropic-created.json"))!);
        Assert.Equal((AnthropicBatchId, BatchStatus.InProgress, new BatchCounts(4, 0, 0, 4)), (created.Id, created.Status, created.Counts));
        Assert.Equal(created.CreatedAt!.Value.AddDays(1), created.ExpiresAt);
        var ended = Anthropic.AnthropicBatchProvider.Parse(JsonNode.Parse(Fixture("batch-anthropic-ended.json"))!);
        Assert.Equal((BatchStatus.Completed, new BatchCounts(4, 3, 1, 0)), (ended.Status, ended.Counts));
        Assert.Equal(334.66, (ended.EndedAt - ended.CreatedAt)!.Value.TotalSeconds, 0.01);

        // Finished after cancellation and with expired requests: "ended" at Anthropic, different states in Ziarno.
        var cancelled = JsonNode.Parse(Fixture("batch-anthropic-ended.json"))!;
        cancelled["cancel_initiated_at"] = "2026-11-06T12:44:00Z";
        Assert.Equal(BatchStatus.Cancelled, Anthropic.AnthropicBatchProvider.Parse(cancelled).Status);
        var expired = JsonNode.Parse(Fixture("batch-anthropic-ended.json"))!;
        expired["request_counts"]!["expired"] = 2L;
        Assert.Equal((BatchStatus.Expired, 6), (Anthropic.AnthropicBatchProvider.Parse(expired).Status, Anthropic.AnthropicBatchProvider.Parse(expired).Counts.Total));
        var canceling = JsonNode.Parse(Fixture("batch-anthropic-created.json"))!;
        canceling["processing_status"] = "canceling";
        Assert.Equal(BatchStatus.Cancelling, Anthropic.AnthropicBatchProvider.Parse(canceling).Status);
    }

    [Fact]
    public void Anthropic_results_from_a_recording_with_an_error_of_a_single_request()
    {
        var results = Anthropic.AnthropicBatchProvider.ParseResults(Fixture("batch-anthropic-results.jsonl"), "anthropic", "claude-haiku-5-5").ToList();
        Assert.Equal(["bledne", "stolica", "kolor", "dodawanie"], results.Select(r => r.CustomId));
        var invalid = results[0];
        Assert.Equal((BatchItemOutcome.Failed, LlmErrorKind.InvalidRequest, "invalid_request_error"), (invalid.Outcome, invalid.Error!.Kind, invalid.Error.ProviderCode));
        Assert.Contains("temperature: Extra inputs are not permitted", invalid.Error.Message, StringComparison.Ordinal);
        var capital = results[1].Response!;
        Assert.Equal(("Warszawa", 24L, 7L, ChatFinishReason.Stop), (capital.Text, capital.Usage!.InputTokenCount, capital.Usage.OutputTokenCount, capital.FinishReason));
        Assert.Equal("msg_011CgmhJuzJQw7DFQfbsoZB6", capital.ResponseId);
    }

    [Fact]
    public async Task Anthropic_full_flow_on_recordings_half_cost_and_payer_from_the_identifier()
    {
        var polls = 0;
        var server = Server((method, path, _) => (method, path) switch
        {
            ("POST", "/v1/messages/batches") => Reply.Fixture("batch-anthropic-created.json"),
            ("GET", "/v1/messages/batches/" + AnthropicBatchId) => Interlocked.Increment(ref polls) switch
            {
                1 => new Reply(529, "application/json", """{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}"""),
                2 => Reply.Fixture("batch-anthropic-created.json"),
                _ => Reply.Fixture("batch-anthropic-ended.json"),
            },
            ("GET", "/v1/messages/batches/" + AnthropicBatchId + "/results") => Reply.Fixture("batch-anthropic-results.jsonl"),
            _ => Reply.NotFound,
        });
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 1m));
        var sink = new Collector();
        var services = new ServiceCollection();
        services.AddSingleton<ILlmBudget>(budget);
        services.AddSingleton<ILlmUsageSink>(sink);
        services.AddZiarno(o =>
        {
            o.Providers["anthropic"] = new() { Type = "Anthropic", Endpoint = server.Url, ApiKey = "nieistotny", TimeoutSeconds = 5 };
            o.Models["haiku"] = new() { Provider = "anthropic", Model = "claude-haiku-5-5", Reasoning = "none", MaxOutputTokens = 200, Pricing = Haiku };
            o.Tasks["partia"] = new() { Model = "haiku" };
            o.Tasks["inne"] = new() { Model = "haiku" };
        }).AddAnthropic();
        await using var host = services.BuildServiceProvider();
        var ai = host.GetRequiredService<IZiarno>();

        BatchJob job;
        using (LlmBudget.For(new BudgetSubject("firma-a", "jan")))
        {
            job = await ai.Batch("partia").SubmitAsync(
            [
                new("stolica", "Podaj stolicę Polski jednym słowem."), new("dodawanie", "Ile to 17 + 25? Odpowiedz samą liczbą."),
                new("kolor", "Jakiego koloru jest niebo w pogodny dzień? Jedno słowo."), new("bledne", "Napisz jedno słowo."),
            ], Ct);
        }

        Assert.Equal((BatchStatus.InProgress, "partia", "haiku", "anthropic", AnthropicBatchId), (job.Status, job.Task, job.Model, job.Provider, job.ProviderBatchId));
        Assert.Equal(0m, budget.Spent("firma-a").Today);   // the check before sending leaves no cost

        // Another batch client, without a payer in the flow (a worker): tenant, task and model come from the identifier; a 529 during a state check does not stop the wait.
        var other = ai.Batch("inne");
        var ended = await other.WaitAsync(job.Id, TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(30), Ct);
        Assert.Equal((BatchStatus.Completed, 3), (ended.Status, polls));
        var results = await other.GetResultsAsync(job.Id, cancellationToken: Ct);

        Assert.Equal((3, 1), (results.Succeeded, results.Failed));
        Assert.Equal(("Warszawa", "42", "Niebieskie"), (results.Text("stolica"), results.Text("dodawanie"), results.Text("kolor")));
        Assert.Equal(LlmErrorKind.InvalidRequest, results["bledne"]!.Error!.Kind);
        Assert.Null(results.Text("bledne"));

        // Cost as measured live: capital 24/7 tokens = USD 0.00000295 at half price; total 0.00000905 (regular price 0.0000181).
        Assert.Equal(0.00000295m, results["stolica"]!.Cost);
        Assert.Equal(0.00000905m, results.Cost);
        Assert.Equal(("haiku", "anthropic", 0.00000295m), (
            results["stolica"]!.Response!.AdditionalProperties![ZiarnoKeys.Model], results["stolica"]!.Response!.AdditionalProperties![ZiarnoKeys.Provider],
            results["stolica"]!.Response!.AdditionalProperties![ZiarnoKeys.Cost]));

        Assert.Equal(4, sink.Records.Count);
        Assert.All(sink.Records, r => Assert.Equal(("batch", "partia", "haiku", "firma-a", "jan"), (r.Operation, r.Task, r.Model, r.Tenant, r.User)));
        Assert.Equal(results.Cost, sink.Records.Sum(r => r.Cost ?? 0));
        var failed = Assert.Single(sink.Records, r => !r.Success);
        Assert.Equal((LlmErrorKind.InvalidRequest, (decimal?)null), (failed.Error, failed.Cost));
        Assert.Equal(results.Cost, budget.Spent("firma-a").Today);   // budget = usage table

        // Fetching again without records: the cost is not counted a second time.
        var again = await other.GetResultsAsync(job.Id, recordUsage: false, Ct);
        Assert.Equal(3, again.Succeeded);
        Assert.Equal(4, sink.Records.Count);
        Assert.Equal(results.Cost, budget.Spent("firma-a").Today);
    }

    [Fact]
    public async Task Results_of_a_running_batch_are_an_error_and_waiting_with_a_limit_returns_the_state()
    {
        var server = Server((_, path, _) => path.StartsWith("/v1/messages/batches", StringComparison.Ordinal) ? Reply.Fixture("batch-anthropic-created.json") : Reply.NotFound);
        await using var host = AnthropicHost(server, "claude-haiku-5-5");
        var batch = host.GetRequiredService<IZiarno>().Batch("t");
        var job = await batch.SubmitAsync([new BatchRequest("a", "x")], Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => batch.GetResultsAsync(job.Id, cancellationToken: Ct));
        var waited = await batch.WaitAsync(job.Id, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(200), Ct);
        Assert.False(waited.IsEnded);
        Assert.Equal(BatchStatus.InProgress, waited.Status);

        // A limit shorter than the interval: a second check at the end of the limit, not an immediate return and not an hour of waiting.
        var before = server.Requests.Count;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await batch.WaitAsync(job.Id, TimeSpan.FromHours(1), TimeSpan.FromSeconds(3), Ct);
        Assert.InRange(watch.ElapsedMilliseconds, 2_900, 20_000);
        Assert.Equal(2, server.Requests.Count - before);
    }

    /// <summary><see cref="Timeout.InfiniteTimeSpan"/> behaves like an omitted timeout.</summary>
    [Fact]
    public async Task Explicit_infinite_wait_polls_until_completion()
    {
        var polls = 0;
        var server = Server((method, path, _) => !path.StartsWith("/v1/messages/batches", StringComparison.Ordinal) ? Reply.NotFound
            : Reply.Fixture(method == "GET" && Interlocked.Increment(ref polls) > 2 ? "batch-anthropic-ended.json" : "batch-anthropic-created.json"));
        await using var host = AnthropicHost(server, "claude-haiku-5-5");
        var batch = host.GetRequiredService<IZiarno>().Batch("t");
        var job = await batch.SubmitAsync([new BatchRequest("a", "x")], Ct);

        var ended = await batch.WaitAsync(job.Id, TimeSpan.FromMilliseconds(10), Timeout.InfiniteTimeSpan, Ct);

        Assert.Equal((BatchStatus.Completed, 3), (ended.Status, polls));
    }

    /// <summary>A status check without an answer does not extend the wait to the HTTP timeout: the last known state, or a timeout error without one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Waiting_with_a_limit_ends_although_a_status_check_hangs(bool stateKnown)
    {
        var state = Ziarno.Testing.FaultyReply.FromFile(Path.Combine(AppContext.BaseDirectory, "Fixtures", "batch-anthropic-created.json"));
        await using var server = stateKnown
            ? new Ziarno.Testing.FaultyProvider(state, Ziarno.Testing.FaultyReply.Silent())
            : new Ziarno.Testing.FaultyProvider(Ziarno.Testing.FaultyReply.Silent());
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["p"] = new() { Type = "Anthropic", Endpoint = server.Url, ApiKey = "offline-fixture", TimeoutSeconds = 60 };
            o.Models["claude"] = new() { Provider = "p", Model = "claude-haiku-5-5", Pricing = Pricing };
            o.Tasks["t"] = new() { Model = "claude" };
        }).AddAnthropic();
        await using var host = services.BuildServiceProvider();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var wait = host.GetRequiredService<IZiarno>().Batch("t")
            .WaitAsync("zb1:t:claude:msgbatch_1", TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(200), Ct);

        if (stateKnown)
        {
            Assert.Equal(BatchStatus.InProgress, (await wait).Status);
        }
        else
        {
            Assert.Equal(LlmErrorKind.Timeout, (await Assert.ThrowsAsync<LlmException>(() => wait)).Kind);
        }

        Assert.InRange(watch.Elapsed.TotalSeconds, 0.2, 30);
    }

    /// <summary>Only the end of the waiting time means "not finished yet"; a cancellation that comes from the provider goes to the caller.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(60)]
    public async Task Cancellation_from_the_provider_does_not_end_the_wait_as_a_state(int? timeoutSeconds)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["p"] = new() { Type = "CancellingBatch" };
            o.Models["m"] = new() { Provider = "p", Model = "m" };
            o.Tasks["t"] = new() { Model = "m" };
        }).AddProvider<CancellingBatchProvider>();
        await using var host = services.BuildServiceProvider();
        var batch = host.GetRequiredService<IZiarno>().Batch("t");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => batch.WaitAsync(
            "zb1:t:m:batch_1", TimeSpan.FromMilliseconds(1), timeoutSeconds is { } s ? TimeSpan.FromSeconds(s) : null, Ct));
    }

    /// <summary>The first state check answers; the second one is canceled by a token of the provider.</summary>
    private sealed class CancellingBatchProvider : IZiarnoProvider, IBatchProvider
    {
        private int _checks;

        public IReadOnlyCollection<string> Types { get; } = ["CancellingBatch"];
        public int MaxRequests => 10;

        public IChatClient CreateChatClient(ProviderContext context) => throw new NotSupportedException();
        public string? BatchUnsupportedReason(ProviderOptions options) => null;
        public IBatchProvider CreateBatchProvider(ProviderContext context) => this;

        public Task<ProviderBatch> GetAsync(string batchId, string modelId, CancellationToken cancellationToken) => ++_checks == 1
            ? Task.FromResult(new ProviderBatch(batchId, BatchStatus.InProgress, new BatchCounts(1, 0, 0, 1)))
            : throw new OperationCanceledException(new CancellationToken(canceled: true));

        public Task<ProviderBatch> SubmitAsync(string modelId, IReadOnlyList<ProviderBatchRequest> requests, string task, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProviderBatch> CancelAsync(string batchId, string modelId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<ProviderBatchResult>> GetResultsAsync(ProviderBatch batch, string modelId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Identifier_with_a_model_outside_the_configuration_is_a_clear_error()
    {
        var server = Server((_, _, _) => Reply.NotFound);
        await using var host = AnthropicHost(server, "claude-haiku-5-5");
        var batch = host.GetRequiredService<IZiarno>().Batch("t");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => batch.GetAsync("zb1:t:usuniety:msgbatch_1", Ct));
        Assert.Contains("'usuniety'", error.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ArgumentException>(() => batch.GetAsync("batch_bez_prefiksu", Ct));
    }

    private const string OpenAIBatchId = "batch_6aedcb8ab43c8190a45d20b0f747cf35";

    // gpt-6-luna pricing (Global rates); the cost from the recording is comparable with a live measurement.
    private static readonly ModelPricing Luna = new()
    {
        InputPerMillion = 0.10m, CachedInputPerMillion = 0.01m, OutputPerMillion = 0.50m, CacheWriteInputPerMillion = 0.125m,
    };

    [Fact]
    public void OpenAI_batch_state_from_recordings()
    {
        static ProviderBatch Parse(string name)
        {
            using var document = System.Text.Json.JsonDocument.Parse(Fixture(name));
            return OpenAI.OpenAIBatchProvider.ParseBatch(document.RootElement);
        }

        var created = Parse("batch-openai-created.json");
        Assert.Equal((BatchStatus.Validating, new BatchCounts(0, 0, 0, 0), (DateTimeOffset?)null), (created.Status, created.Counts, created.EndedAt));
        var completed = Parse("batch-openai-completed.json");
        Assert.Equal((OpenAIBatchId, BatchStatus.Completed, new BatchCounts(4, 3, 1, 0)), (completed.Id, completed.Status, completed.Counts));
        Assert.Equal(173, (completed.EndedAt - completed.CreatedAt)!.Value.TotalSeconds);
        Assert.Equal(new OpenAI.OpenAIBatchProvider.BatchFiles("file-BdTeKt9TrzmjCGcwq6HNWL", "file-8GjXoKKTQCDW3mA6pEg2rk"), completed.State);
        Assert.Equal((BatchStatus.Cancelling, 4), (Parse("batch-openai-cancelling.json").Status, Parse("batch-openai-cancelling.json").Counts.Processing));
        var cancelled = Parse("batch-openai-cancelled.json");
        Assert.Equal((BatchStatus.Cancelled, new OpenAI.OpenAIBatchProvider.BatchFiles(null, null)), (cancelled.Status, cancelled.State));
    }

    [Fact]
    public void OpenAI_results_from_recordings_of_the_output_and_error_files()
    {
        var output = OpenAI.OpenAIBatchProvider.ParseResults(Fixture("batch-openai-output.jsonl"), "openai", "gpt-6-luna").ToList();
        Assert.Equal(["stolica", "dodawanie", "kolor"], output.Select(r => r.CustomId));
        Assert.All(output, r => Assert.Equal(BatchItemOutcome.Succeeded, r.Outcome));
        var sum = output[1].Response!;
        Assert.Equal(("42", 25L, 26L), (sum.Text, sum.Usage!.InputTokenCount, sum.Usage.OutputTokenCount));
        Assert.True(sum.Usage.ReasoningTokenCount > 0);
        Assert.Contains(sum.Messages[0].Contents, c => c is TextReasoningContent);   // encrypted reasoning to replay, as in chat

        var errors = OpenAI.OpenAIBatchProvider.ParseResults(Fixture("batch-openai-errors.jsonl"), "openai", "gpt-6-luna").Single();
        Assert.Equal(("bledne", BatchItemOutcome.Failed), (errors.CustomId, errors.Outcome));
        Assert.Equal((LlmErrorKind.InvalidRequest, 400, "decimal_above_max_value"), (errors.Error!.Kind, errors.Error.StatusCode, errors.Error.ProviderCode));

        // Expired and cancelled requests (the format from the Batch API guide: error without response) are not charged.
        var expired = OpenAI.OpenAIBatchProvider.ParseResults(
            """{"id":"r1","custom_id":"x","response":null,"error":{"code":"batch_expired","message":"This request could not be executed before the completion window expired."}}""",
            "openai", "gpt-6-luna").Single();
        Assert.Equal((BatchItemOutcome.Expired, LlmErrorKind.Timeout), (expired.Outcome, expired.Error!.Kind));
    }

    [Fact]
    public void Anthropic_cancellation_from_recordings()
    {
        Assert.Equal(BatchStatus.Cancelling, Anthropic.AnthropicBatchProvider.Parse(JsonNode.Parse(Fixture("batch-anthropic-canceling.json"))!).Status);
        var cancelled = Anthropic.AnthropicBatchProvider.Parse(JsonNode.Parse(Fixture("batch-anthropic-cancelled.json"))!);
        Assert.Equal((BatchStatus.Cancelled, new BatchCounts(2, 0, 2, 0)), (cancelled.Status, cancelled.Counts));
        var results = Anthropic.AnthropicBatchProvider.ParseResults(Fixture("batch-anthropic-canceled-results.jsonl"), "anthropic", "claude-haiku-5-5").ToList();
        Assert.Equal(2, results.Count);
        Assert.All(results, r => Assert.Equal((BatchItemOutcome.Cancelled, (ChatResponse?)null), (r.Outcome, r.Response)));
    }

    [Fact]
    public async Task OpenAI_full_flow_on_recordings_result_files_and_half_cost()
    {
        var server = Server((method, path, _) => (method, path) switch
        {
            ("POST", "/v1/files") => Reply.Fixture("batch-openai-file.json"),
            ("POST", "/v1/batches") => Reply.Fixture("batch-openai-created.json"),
            ("GET", "/v1/batches/" + OpenAIBatchId) => Reply.Fixture("batch-openai-completed.json"),
            ("GET", "/v1/files/file-BdTeKt9TrzmjCGcwq6HNWL/content") => Reply.Fixture("batch-openai-output.jsonl"),
            ("GET", "/v1/files/file-8GjXoKKTQCDW3mA6pEg2rk/content") => Reply.Fixture("batch-openai-errors.jsonl"),
            _ => Reply.NotFound,
        });
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 1m));
        var sink = new Collector();
        var services = new ServiceCollection();
        services.AddSingleton<ILlmBudget>(budget);
        services.AddSingleton<ILlmUsageSink>(sink);
        services.AddZiarno(o =>
        {
            o.Providers["openai"] = new() { Type = "OpenAI", Endpoint = server.Url + "v1", ApiKey = "nieistotny", TimeoutSeconds = 5 };
            o.Models["luna"] = new() { Provider = "openai", Model = "gpt-6-luna", Reasoning = "low", MaxOutputTokens = 200, Pricing = Luna };
            o.Tasks["partia"] = new() { Model = "luna" };
        }).AddOpenAI();
        await using var host = services.BuildServiceProvider();
        var batch = host.GetRequiredService<IZiarno>().Batch("partia");

        BatchJob job;
        using (LlmBudget.For(new BudgetSubject("firma-b")))
        {
            job = await batch.SubmitAsync(
            [
                new("stolica", "Podaj stolicę Polski jednym słowem."), new("dodawanie", "Ile to 17 + 25? Odpowiedz samą liczbą."),
                new("kolor", "Jakiego koloru jest niebo w pogodny dzień? Jedno słowo."), new("bledne", "Napisz jedno słowo."),
            ], Ct);
        }

        Assert.Equal((BatchStatus.Validating, OpenAIBatchId), (job.Status, job.ProviderBatchId));
        var upload = server.Body("/v1/files");
        Assert.Equal(4, upload.Split('\n').Count(l => l.StartsWith("{\"custom_id\"", StringComparison.Ordinal)));

        var results = await batch.GetResultsAsync(job.Id, cancellationToken: Ct);
        Assert.Equal((3, 1), (results.Succeeded, results.Failed));
        Assert.Equal(("Warszawa", "42", "Niebieskie"), (results.Text("stolica"), results.Text("dodawanie"), results.Text("kolor")));

        // As measured live: capital 17/7 tokens = USD 0.0000026 at half price, total 0.0000135.
        Assert.Equal(0.0000026m, results["stolica"]!.Cost);
        Assert.Equal(0.0000135m, results.Cost);
        Assert.Equal(4, sink.Records.Count);
        Assert.All(sink.Records, r => Assert.Equal(("batch", "firma-b", "luna"), (r.Operation, r.Tenant, r.Model)));
        Assert.Equal(19, sink.Records.Sum(r => r.ReasoningTokens));
        Assert.Equal(results.Cost, budget.Spent("firma-b").Today);
    }

    [Fact]
    public async Task JSONL_stream_of_batch_results_ignores_blank_lines_and_rejects_corrupted_JSON_as_ServerError()
    {
        var openAiOutputWithBlanks = "\n" + Fixture("batch-openai-output.jsonl") + "\n\n";
        var openAiOkServer = Server((method, path, _) => (method, path) switch
        {
            ("GET", "/v1/batches/" + OpenAIBatchId) => Reply.Fixture("batch-openai-completed.json"),
            ("GET", "/v1/files/file-BdTeKt9TrzmjCGcwq6HNWL/content") => new Reply(200, "application/jsonl", openAiOutputWithBlanks),
            ("GET", "/v1/files/file-8GjXoKKTQCDW3mA6pEg2rk/content") => new Reply(200, "application/jsonl", "\n\n"),
            _ => Reply.NotFound,
        });
        await using (var sp = OpenAIHost(openAiOkServer))
        {
            var res = await sp.GetRequiredService<IZiarno>().Batch("t").GetResultsAsync("zb1:t:luna:" + OpenAIBatchId, cancellationToken: Ct);
            Assert.Equal(3, res.Succeeded);
            Assert.Equal(0, res.Failed);
        }

        var openAiCorruptServer = Server((method, path, _) => (method, path) switch
        {
            ("GET", "/v1/batches/" + OpenAIBatchId) => Reply.Fixture("batch-openai-completed.json"),
            ("GET", "/v1/files/file-BdTeKt9TrzmjCGcwq6HNWL/content") => new Reply(200, "application/jsonl", "{\"custom_id\":\"stolica\", uszkodzony_json\n"),
            _ => Reply.NotFound,
        });
        await using (var sp = OpenAIHost(openAiCorruptServer))
        {
            var ex = await Assert.ThrowsAsync<LlmException>(() =>
                sp.GetRequiredService<IZiarno>().Batch("t").GetResultsAsync("zb1:t:luna:" + OpenAIBatchId, cancellationToken: Ct));
            Assert.Equal(LlmErrorKind.ServerError, ex.Kind);
        }

        var anthropicCorruptServer = Server((method, path, _) => (method, path) switch
        {
            ("GET", "/v1/messages/batches/msgbatch_corrupt") => Reply.Json("""{"id":"msgbatch_corrupt","processing_status":"ended","request_counts":{"processing":0,"succeeded":1,"errored":0,"canceled":0,"expired":0}}"""),
            ("GET", "/v1/messages/batches/msgbatch_corrupt/results") => new Reply(200, "application/jsonl", "{\"custom_id\":\"a\", urwany"),
            _ => Reply.NotFound,
        });
        await using (var sp = AnthropicHost(anthropicCorruptServer, "claude-haiku-5-5"))
        {
            var ex = await Assert.ThrowsAsync<LlmException>(() =>
                sp.GetRequiredService<IZiarno>().Batch("t").GetResultsAsync("zb1:t:claude:msgbatch_corrupt", cancellationToken: Ct));
            Assert.Equal(LlmErrorKind.ServerError, ex.Kind);
        }

        var openAiScalarLineServer = Server((method, path, _) => (method, path) switch
        {
            ("GET", "/v1/batches/" + OpenAIBatchId) => Reply.Fixture("batch-openai-completed.json"),
            ("GET", "/v1/files/file-BdTeKt9TrzmjCGcwq6HNWL/content") => new Reply(200, "application/jsonl", "123\n"),
            _ => Reply.NotFound,
        });
        await using (var sp = OpenAIHost(openAiScalarLineServer))
        {
            var ex = await Assert.ThrowsAsync<LlmException>(() =>
                sp.GetRequiredService<IZiarno>().Batch("t").GetResultsAsync("zb1:t:luna:" + OpenAIBatchId, cancellationToken: Ct));
            Assert.Equal(LlmErrorKind.ServerError, ex.Kind);
        }
    }

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private sealed class Collector : ILlmUsageSink
    {
        private readonly ConcurrentQueue<LlmUsageRecord> _records = new();

        public IReadOnlyList<LlmUsageRecord> Records => [.. _records];

        public ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken)
        {
            _records.Enqueue(record);
            return ValueTask.CompletedTask;
        }
    }

    private RouteServer Server(Func<string, string, string, Reply> route)
    {
        var server = new RouteServer(route);
        _servers.Add(server);
        return server;
    }

    private static ServiceProvider OpenAIHost(RouteServer server, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        configure?.Invoke(services);
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["openai"] = new() { Type = "OpenAI", Endpoint = server.Url + "v1", ApiKey = "nieistotny", TimeoutSeconds = 5 };
            o.Models["luna"] = new() { Provider = "openai", Model = "gpt-6-luna", Reasoning = "low", MinReasoning = "low", Pricing = Pricing };
            o.Tasks["t"] = new() { Model = "luna", Instructions = "Instrukcje zadania." };
        }).AddOpenAI();
        return services.BuildServiceProvider();
    }

    private static ServiceProvider AnthropicHost(RouteServer server, string model, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        configure?.Invoke(services);
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["anthropic"] = new() { Type = "Anthropic", Endpoint = server.Url, ApiKey = "nieistotny", TimeoutSeconds = 5 };
            o.Models["claude"] = new() { Provider = "anthropic", Model = model, Pricing = Pricing };
            o.Tasks["t"] = new() { Model = "claude", Instructions = "Instrukcje zadania." };
        }).AddAnthropic();
        return services.BuildServiceProvider();
    }

    /// <summary>A response of the local server; <see cref="Drop"/> means the connection is dropped without a response.</summary>
    internal sealed record Reply(int Status, string ContentType, string Body, string ExtraHeaders = "")
    {
        public static readonly Reply NotFound = new(404, "application/json", """{"error":{"message":"nie ma (test)","type":"invalid_request_error"}}""");

        public static readonly Reply Drop = new(-1, "", "");

        public static Reply Json(string body) => new(200, "application/json", body);

        public static Reply Fixture(string name) => new(200, name.EndsWith(".jsonl", StringComparison.Ordinal) ? "application/jsonl" : "application/json",
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name)));
    }

    /// <summary>A local HTTP/1.1 server on a socket: responds by method and path and remembers the request bodies.</summary>
    internal sealed class RouteServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Func<string, string, string, Reply> _route;

        public RouteServer(Func<string, string, string, Reply> route)
        {
            _route = route;
            _listener.Start();
            _ = AcceptAsync();
        }

        public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";

        public ConcurrentQueue<(string Method, string Path, string Body)> Requests { get; } = new();

        public string Body(string path) => Requests.Last(r => r.Path == path).Body;

        public void Dispose() => _listener.Stop();

        private async Task AcceptAsync()
        {
            while (true)
            {
                Socket socket;
                try
                {
                    socket = await _listener.AcceptSocketAsync();
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }

                _ = ServeAsync(socket);
            }
        }

        private async Task ServeAsync(Socket socket)
        {
            try
            {
                var (method, path, body) = await ReadRequestAsync(socket);
                Requests.Enqueue((method, path, body));
                var reply = _route(method, path, body);
                if (reply.Status < 0)
                {
                    socket.LingerState = new LingerOption(true, 0);
                    socket.Close();
                    return;
                }

                var bytes = Encoding.UTF8.GetBytes(reply.Body);
                await socket.SendAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {reply.Status} X\r\nContent-Type: {reply.ContentType}\r\nContent-Length: {bytes.Length}\r\n{reply.ExtraHeaders}Connection: close\r\n\r\n"));
                await socket.SendAsync(bytes);
                socket.Shutdown(SocketShutdown.Both);
                socket.Dispose();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
            {
                socket.Dispose();
            }
        }

        private static async Task<(string Method, string Path, string Body)> ReadRequestAsync(Socket socket)
        {
            var buffer = new List<byte>();
            var chunk = new byte[65536];
            var headerEnd = -1;
            var contentLength = 0;
            var head = "";
            while (true)
            {
                var read = await socket.ReceiveAsync(chunk);
                if (read == 0)
                {
                    break;
                }

                buffer.AddRange(chunk.AsSpan(0, read).ToArray());
                if (headerEnd < 0)
                {
                    var text = Encoding.ASCII.GetString([.. buffer]);
                    var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (end >= 0)
                    {
                        headerEnd = end + 4;
                        head = text[..end];
                        var line = head.Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                        contentLength = line is null ? 0 : int.Parse(line["Content-Length:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
                    }
                }

                if (headerEnd >= 0 && buffer.Count >= headerEnd + contentLength)
                {
                    break;
                }
            }

            var parts = head.Split("\r\n")[0].Split(' ');
            var path = parts.Length > 1 ? parts[1].Split('?')[0] : "";
            return (parts[0], path, headerEnd < 0 ? "" : Encoding.UTF8.GetString([.. buffer.Skip(headerEnd)]));
        }
    }

    [Fact]
    public async Task Batch_is_sent_when_the_AI_switch_admits_it_and_the_permits_are_released()
    {
        var server = Server((_, path, _) => path switch
        {
            "/v1/files" => Reply.Fixture("batch-openai-file.json"),
            "/v1/batches" => Reply.Fixture("batch-openai-created.json"),
            _ => Reply.NotFound,
        });
        var gate = new SwitchGate(admitted: int.MaxValue);
        await using var host = OpenAIHost(server, services => services.AddSingleton<IAiSwitchGate>(gate));
        using var payer = new ZiarnoContext("firma", "jan").Use();
        using var actor = new AiAuditContext("firma", "jan") { Role = "kupiec", Team = "grupa" }.Use();
        using var operation = AiOperationScope.Begin("analiza");
        using var scope = new AiSwitchScope("firma", "zakupy", "analiza", Role: "kupiec", Team: "grupa", Category: "plik").Use();

        // The gate is asked at the HTTP boundary; without it every batch would end with an "AI switch paused" exception.
        var job = await host.GetRequiredService<IZiarno>().Batch("t").SubmitAsync([new BatchRequest("a", "x")], Ct);

        Assert.Equal(BatchStatus.Validating, job.Status);
        Assert.Equal(["/v1/files", "/v1/batches"], server.Requests.Select(r => r.Path));
        Assert.Equal((2, 2), (gate.Entered, gate.Released));
    }

    /// <summary>A pause between the file upload and creating the batch: the batch is not created and the permit for the file does not stay in the store.</summary>
    [Fact]
    public async Task AI_pause_after_the_file_upload_creates_no_batch_and_leaves_no_permit()
    {
        var server = Server((_, path, _) => path == "/v1/files" ? Reply.Fixture("batch-openai-file.json") : Reply.NotFound);
        var gate = new SwitchGate(admitted: 1);
        await using var host = OpenAIHost(server, services => services.AddSingleton<IAiSwitchGate>(gate));
        using var payer = new ZiarnoContext("firma", "jan").Use();
        using var actor = new AiAuditContext("firma", "jan") { Role = "kupiec", Team = "grupa" }.Use();
        using var operation = AiOperationScope.Begin("analiza");
        using var scope = new AiSwitchScope("firma", "zakupy", "analiza", Role: "kupiec", Team: "grupa", Category: "plik").Use();

        var error = await Assert.ThrowsAsync<LlmException>(() =>
            host.GetRequiredService<IZiarno>().Batch("t").SubmitAsync([new BatchRequest("a", "x")], Ct));

        Assert.True(error.IsAiSwitchPaused);
        Assert.Equal("/v1/files", Assert.Single(server.Requests).Path);
        Assert.Equal((2, 1, 1), (gate.Asked, gate.Entered, gate.Released));
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("anthropic")]
    public async Task Paused_AI_does_not_block_cancelling_a_batch(string provider)
    {
        var openAi = provider == "openai";
        var cancelPath = openAi ? $"/v1/batches/{OpenAIBatchId}/cancel" : $"/v1/messages/batches/{AnthropicBatchId}/cancel";
        var server = Server((method, path, _) => method == "POST" && path == cancelPath
            ? Reply.Fixture(openAi ? "batch-openai-cancelling.json" : "batch-anthropic-canceling.json")
            : Reply.NotFound);
        var gate = new SwitchGate(admitted: 0);
        await using var host = openAi
            ? OpenAIHost(server, services => services.AddSingleton<IAiSwitchGate>(gate))
            : AnthropicHost(server, "claude-haiku-5-5", services => services.AddSingleton<IAiSwitchGate>(gate));
        var batch = host.GetRequiredService<IZiarno>().Batch("t");
        using var payer = new ZiarnoContext("firma", "operator").Use();
        using var actor = new AiAuditContext("firma", "operator") { Role = "administrator", Team = "it" }.Use();
        using var operation = AiOperationScope.Begin("analiza");
        using var scope = new AiSwitchScope("firma", "zakupy", "analiza", Role: "administrator", Team: "it", Category: "plik").Use();

        // Cancelling lowers the cost, so it goes to the provider without asking the switch.
        var job = await batch.CancelAsync(openAi ? "zb1:t:luna:" + OpenAIBatchId : "zb1:t:claude:" + AnthropicBatchId, Ct);

        Assert.Equal(BatchStatus.Cancelling, job.Status);
        Assert.Equal(("POST", cancelPath), (server.Requests.Single().Method, server.Requests.Single().Path));
        Assert.Equal(0, gate.Asked);

        // Only cancelling is exempt: a new batch in the same flow is still stopped before sending.
        var error = await Assert.ThrowsAsync<LlmException>(() => batch.SubmitAsync([new BatchRequest("a", "x")], Ct));
        Assert.True(error.IsAiSwitchPaused);
        Assert.Single(server.Requests);
    }

    /// <summary>An AI switch that admits the first <paramref name="admitted"/> requests and refuses the next ones.</summary>
    private sealed class SwitchGate(int admitted) : IAiSwitchGate
    {
        private int _asked;
        private int _entered;
        private int _released;

        public int Asked => Volatile.Read(ref _asked);
        public int Entered => Volatile.Read(ref _entered);
        public int Released => Volatile.Read(ref _released);

        public ValueTask<IAsyncDisposable?> TryEnterAsync(AiSwitchScope target, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _asked) > admitted)
            {
                return ValueTask.FromResult<IAsyncDisposable?>(null);
            }

            Interlocked.Increment(ref _entered);
            return ValueTask.FromResult<IAsyncDisposable?>(new Permit(this));
        }

        private sealed class Permit(SwitchGate gate) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref gate._released);
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>The payer from the options of a request comes before the surrounding scope, as in chat.</summary>
    [Fact]
    public async Task Payer_given_in_the_request_options_pays_for_the_batch()
    {
        var server = Server((_, _, _) => Reply.NotFound);
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 0.000001m));
        await using var host = OpenAIHost(server, services =>
        {
            services.AddSingleton<ILlmBudget>(budget);
            services.AddSingleton(new BudgetOptions { RequireSubject = true });
        });
        var batch = host.GetRequiredService<IZiarno>().Batch("t");
        BatchRequest For(string id, string tenant) => new(id, new string('x', 3000), new ChatOptions().WithBudget(new BudgetSubject(tenant)));

        var error = await Assert.ThrowsAsync<LlmException>(() => batch.SubmitAsync([For("a", "firma-a")], Ct));
        Assert.Equal(LlmErrorKind.BudgetExceeded, error.Kind);
        using (LlmBudget.For(new BudgetSubject("firma-b")))
        {
            await Assert.ThrowsAsync<ArgumentException>(() => batch.SubmitAsync([For("a", "firma-a"), new BatchRequest("b", "x")], Ct));
        }

        Assert.Empty(server.Requests);
    }
}
