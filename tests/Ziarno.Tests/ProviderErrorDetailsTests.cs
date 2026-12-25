using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Google;
using Ziarno.OpenAI;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Provider error details in <see cref="LlmException"/>: <see cref="LlmException.ProviderMessage"/> (the message without the Ziarno
/// prefix), <see cref="LlmException.ProviderStatus"/> and all Google <see cref="LlmException.ProviderReasons"/>. They are checked on
/// recorded provider errors (Vertex without billing, Gemini API: invalid key and daily limit, Azure: content filter and missing
/// deployment, OpenAI and Anthropic: an invalid request from a batch) and through the pipeline layers (retries, failover, model cost)
/// on a local provider that returns a recorded error body.
/// </summary>
public sealed class ProviderErrorDetailsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static string GoogleMessage(string name) => JsonNode.Parse(Fixture(name))!["error"]!["message"]!.GetValue<string>();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Billing_refusal_stops_the_task_even_after_the_circuit_breaker_opened(bool streaming)
    {
        await using var primary = new FaultyProvider(FaultyReply.Status(403, Fixture("images/vertex-count-tokens-billing-disabled.json")));
        await using var backup = new FaultyProvider(FaultyReply.Status(400, Fixture("google-errors/gemini-api-400-invalid-key.json")));
        using var host = HostZModelemZapasowym(primary, backup);
        var ai = host.GetRequiredService<IZiarno>();

        // A regular task fails over and opens the shared circuit breaker of the primary model.
        var previous = await BladCzatu(ai.Chat("default"), streaming);
        Assert.Equal("backup", previous.ModelAlias);
        Assert.Single(backup.Requests);

        var stopped = await BladCzatu(ai.Chat("extraction"), streaming);

        Assert.Equal("primary", stopped.ModelAlias);
        Assert.Equal("BILLING_DISABLED", stopped.ProviderCode);
        Assert.True(stopped.IsProviderBillingFailure);
        Assert.Equal(2, primary.Requests.Count);
        Assert.Single(backup.Requests);
        Assert.Null(ai.Route("extraction").HedgeAfterSeconds);
    }

    [Theory]
    [InlineData(false, "gemini-api-429-per-day.json")]
    [InlineData(true, "gemini-api-429-per-day.json")]
    [InlineData(false, "gemini-api-429-per-minute.json")]
    [InlineData(true, "gemini-api-429-per-minute.json")]
    public async Task Rate_limit_still_allows_a_fallback(bool streaming, string fixture)
    {
        await using var primary = new FaultyProvider(FaultyReply.Status(429, Fixture("google-errors/" + fixture)));
        await using var backup = new FaultyProvider(FaultyReply.Status(400, Fixture("google-errors/gemini-api-400-invalid-key.json")));
        using var host = HostZModelemZapasowym(primary, backup);

        var error = await BladCzatu(host.GetRequiredService<IZiarno>().Chat("extraction"), streaming);

        Assert.Equal("backup", error.ModelAlias);
        Assert.Single(primary.Requests);
        Assert.Single(backup.Requests);
        Assert.False(GoogleErrors.FromHttp(429, null, Fixture("google-errors/" + fixture), "gemini", "gemini-3.8-flash").IsProviderBillingFailure);
    }

    [Theory]
    [InlineData(403, "PERMISSION_DENIED", "BILLING_DISABLED", "billingDisabled")]
    [InlineData(403, "PERMISSION_DENIED", "requires billing to be enabled", "requires that billing is not enabled")]
    [InlineData(429, "RESOURCE_EXHAUSTED", "requires billing to be enabled", "- billing is not enabled")]
    public void A_billing_refusal_has_one_kind_however_Google_words_it(int status, string rpcStatus, string recorded, string worded)
    {
        var body = Fixture("images/vertex-count-tokens-billing-disabled.json");
        Assert.Contains(recorded, body, StringComparison.Ordinal);
        body = body.Replace(recorded, worded, StringComparison.Ordinal).Replace("PERMISSION_DENIED", rpcStatus, StringComparison.Ordinal);
        if (worded != "billingDisabled") body = body.Replace("BILLING_DISABLED", "OTHER", StringComparison.Ordinal);
        else body = body.Replace("requires billing to be enabled", "is off", StringComparison.Ordinal);

        var error = GoogleErrors.FromHttp(status, null, body, "vertex", "gemini-3.8-flash");

        Assert.Equal((LlmErrorKind.QuotaExhausted, true), (error.Kind, error.IsProviderBillingFailure));
    }

    [Fact]
    public void Google_402_means_a_billing_refusal_even_without_a_body()
    {
        var error = GoogleErrors.FromHttp(402, null, "", "gemini", "gemini-3.8-flash");

        Assert.Equal(LlmErrorKind.QuotaExhausted, error.Kind);
        Assert.True(error.IsProviderBillingFailure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refusal_in_a_protected_task_does_not_open_the_shared_circuit_breaker(bool streaming)
    {
        await using var primary = new FaultyProvider(FaultyReply.Status(403, Fixture("images/vertex-count-tokens-billing-disabled.json")));
        await using var backup = new FaultyProvider(FaultyReply.Status(400, Fixture("azure-content-filter-prompt-jailbreak.json")));
        using var host = HostZModelemZapasowym(primary, backup, openAiBackup: true);
        var ai = host.GetRequiredService<IZiarno>();

        Assert.Equal("primary", (await BladCzatu(ai.Chat("extraction"), streaming)).ModelAlias);
        Assert.Empty(backup.Requests);
        Assert.Equal("backup", (await BladCzatu(ai.Chat("default"), streaming)).ModelAlias);
        Assert.Equal(2, primary.Requests.Count);
        Assert.Single(backup.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Circuit_breaker_after_a_daily_limit_also_works_in_a_protected_task(bool streaming)
    {
        await using var primary = new FaultyProvider(
            FaultyReply.Status(403, Fixture("images/vertex-count-tokens-billing-disabled.json")),
            FaultyReply.Status(429, Fixture("google-errors/gemini-api-429-per-day.json")),
            FaultyReply.Status(403, Fixture("images/vertex-count-tokens-billing-disabled.json")));
        await using var backup = new FaultyProvider(FaultyReply.Status(400, Fixture("azure-content-filter-prompt-jailbreak.json")));
        using var host = HostZModelemZapasowym(primary, backup, openAiBackup: true);
        var ai = host.GetRequiredService<IZiarno>();

        Assert.Equal("primary", (await BladCzatu(ai.Chat("extraction"), streaming)).ModelAlias);
        Assert.Equal("backup", (await BladCzatu(ai.Chat("default"), streaming)).ModelAlias);
        Assert.Equal("backup", (await BladCzatu(ai.Chat("extraction"), streaming)).ModelAlias);
        Assert.Equal(2, primary.Requests.Count);
        Assert.Equal(2, backup.Requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Limit_circuit_breaker_before_a_billing_refusal_still_defers_the_model(bool streaming)
    {
        await using var earlier = new FaultyProvider(FaultyReply.Status(429, Fixture("google-errors/gemini-api-429-per-day.json")));
        await using var billing = new FaultyProvider(FaultyReply.Status(403, Fixture("images/vertex-count-tokens-billing-disabled.json")));
        await using var last = new FaultyProvider(FaultyReply.Status(400, Fixture("azure-content-filter-prompt-jailbreak.json")));
        using var host = HostZModelemZapasowym(billing, last, openAiBackup: true, earlier: earlier);
        var ai = host.GetRequiredService<IZiarno>();

        Assert.Equal("backup", (await BladCzatu(ai.Chat("default"), streaming)).ModelAlias);
        Assert.Equal("primary", (await BladCzatu(ai.Chat("extraction"), streaming)).ModelAlias);
        Assert.Single(earlier.Requests);
        Assert.Equal(2, billing.Requests.Count);
        Assert.Single(last.Requests);
    }

    private static ServiceProvider HostZModelemZapasowym(
        FaultyProvider primary, FaultyProvider backup, bool openAiBackup = false, FaultyProvider? earlier = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Ziarno:Retry:MaxRetries"] = "0",
            ["Ziarno:Failover:HedgeAfterSeconds"] = "1",
            ["Ziarno:Providers:primary:Type"] = GoogleProvider.GeminiApiType,
            ["Ziarno:Providers:primary:ApiKey"] = "k",
            ["Ziarno:Providers:primary:Endpoint"] = primary.Url + "v1beta",
            ["Ziarno:Providers:backup:Type"] = openAiBackup ? OpenAIProvider.OpenAIType : GoogleProvider.GeminiApiType,
            ["Ziarno:Providers:backup:ApiKey"] = "k",
            ["Ziarno:Providers:backup:Endpoint"] = openAiBackup ? backup.Url : backup.Url + "v1beta",
            ["Ziarno:Models:primary:Provider"] = "primary",
            ["Ziarno:Models:primary:Model"] = "gemini-3.8-flash",
            ["Ziarno:Models:backup:Provider"] = "backup",
            ["Ziarno:Models:backup:Model"] = openAiBackup ? "gpt-6-luna" : "gemini-3.8-flash",
            ["Ziarno:Tasks:default:Model"] = "primary",
            ["Ziarno:Tasks:default:Fallback:0"] = "backup",
            ["Ziarno:Tasks:default:HedgeAfterSeconds"] = "0",
            ["Ziarno:Tasks:extraction:Model"] = "primary",
            ["Ziarno:Tasks:extraction:Fallback:0"] = "backup",
            ["Ziarno:Tasks:extraction:StopOnBillingFailure"] = "true",
        };
        if (earlier is not null)
        {
            settings["Ziarno:Providers:earlier:Type"] = GoogleProvider.GeminiApiType;
            settings["Ziarno:Providers:earlier:ApiKey"] = "k";
            settings["Ziarno:Providers:earlier:Endpoint"] = earlier.Url + "v1beta";
            settings["Ziarno:Models:earlier:Provider"] = "earlier";
            settings["Ziarno:Models:earlier:Model"] = "gemini-3.8-flash";
            foreach (var task in new[] { "default", "extraction" })
            {
                settings[$"Ziarno:Tasks:{task}:Model"] = "earlier";
                settings[$"Ziarno:Tasks:{task}:Fallback:0"] = "primary";
                settings[$"Ziarno:Tasks:{task}:Fallback:1"] = "backup";
            }
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new ServiceCollection().AddZiarno(configuration).AddGoogle().AddOpenAI().Services.BuildServiceProvider();
    }

    private static Task<LlmException> BladCzatu(IChatClient chat, bool streaming) => Assert.ThrowsAsync<LlmException>(async () =>
    {
        if (streaming)
        {
            await foreach (var _ in chat.GetStreamingResponseAsync("Hej", cancellationToken: Ct))
            {
            }
        }
        else
        {
            await chat.GetResponseAsync("Hej", cancellationToken: Ct);
        }
    });

    [Fact]
    public void Vertex_without_billing_message_status_and_reasons()
    {
        var error = GoogleErrors.FromHttp(403, null, Fixture("images/vertex-count-tokens-billing-disabled.json"), "vertex", "gemini-3.8-flash");

        Assert.Equal(LlmErrorKind.QuotaExhausted, error.Kind);
        Assert.Equal(GoogleMessage("images/vertex-count-tokens-billing-disabled.json"), error.ProviderMessage);
        Assert.Equal("PERMISSION_DENIED", error.ProviderStatus);
        Assert.Equal(["BILLING_DISABLED"], error.ProviderReasons);
        Assert.Equal("BILLING_DISABLED", error.ProviderCode);
        Assert.StartsWith("vertex (gemini-3.8-flash) 403 PERMISSION_DENIED: This API method requires billing", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Gemini_API_invalid_key_and_daily_limit_full_multiline_message()
    {
        var key = GoogleErrors.FromHttp(400, null, Fixture("google-errors/gemini-api-400-invalid-key.json"), "gemini", "gemini-3.6-flash");
        Assert.Equal(("API key not valid. Please pass a valid API key.", "INVALID_ARGUMENT"), (key.ProviderMessage, key.ProviderStatus));
        Assert.Equal(["API_KEY_INVALID"], key.ProviderReasons);

        // Daily limit: the Google message has several lines. The Ziarno Message takes the first one, ProviderMessage the whole text; without
        // ErrorInfo (only QuotaFailure, Help and RetryInfo) the list of reasons is empty.
        var daily = GoogleErrors.FromHttp(429, null, Fixture("google-errors/gemini-api-429-per-day.json"), "gemini", "gemini-3.6-flash");
        Assert.Equal(GoogleMessage("google-errors/gemini-api-429-per-day.json"), daily.ProviderMessage);
        Assert.Contains('\n', daily.ProviderMessage!);
        Assert.DoesNotContain("Please retry in", daily.Message, StringComparison.Ordinal);
        Assert.Equal("RESOURCE_EXHAUSTED", daily.ProviderStatus);
        Assert.Empty(daily.ProviderReasons);
        Assert.Equal("GenerateRequestsPerDayPerProjectPerModel-FreeTier", daily.ProviderCode);
    }

    [Fact]
    public void All_Google_reasons_in_order_and_ProviderCode_is_the_first()
    {
        // The body of the Vertex recording with a second ErrorInfo appended (a modified recording: Google returns several reasons, for example
        // when the API is disabled and the project has no billing). The order comes from the response.
        var body = JsonNode.Parse(Fixture("images/vertex-count-tokens-billing-disabled.json"))!;
        body["error"]!["details"]!.AsArray().Add(JsonNode.Parse("""{"@type":"type.googleapis.com/google.rpc.ErrorInfo","reason":"SERVICE_DISABLED","domain":"googleapis.com"}"""));

        var error = GoogleErrors.FromHttp(403, null, body.ToJsonString(), "vertex", "gemini-3.8-flash");

        Assert.Equal(["BILLING_DISABLED", "SERVICE_DISABLED"], error.ProviderReasons);
        Assert.Equal("BILLING_DISABLED", error.ProviderCode);
    }

    [Fact]
    public void Google_long_running_operation_message_and_code_name()
    {
        var status = JsonNode.Parse(Fixture("images/vertex-count-tokens-billing-disabled.json"))!["error"]!.AsObject();
        status["code"] = 7;   // google.rpc.Status of an operation: a gRPC code instead of an HTTP one (PERMISSION_DENIED)

        var error = GoogleErrors.FromOperationStatus(status, "vertex", "veo-3.1-lite-generate-001");

        Assert.Equal(GoogleMessage("images/vertex-count-tokens-billing-disabled.json"), error.ProviderMessage);
        Assert.Equal("PERMISSION_DENIED", error.ProviderStatus);
        Assert.Equal(["BILLING_DISABLED"], error.ProviderReasons);
        Assert.Null(error.StatusCode);
    }

    [Fact]
    public void Azure_and_OpenAI_message_and_type_without_a_list_of_reasons()
    {
        var filter = OpenAIErrors.FromHttp(400, (TimeSpan?)null, Fixture("azure-content-filter-prompt-jailbreak.json"), "azure", "gpt-6-luna-eu");
        Assert.StartsWith("The response was filtered due to the prompt", filter.ProviderMessage, StringComparison.Ordinal);
        Assert.Equal("invalid_request_error", filter.ProviderStatus);
        Assert.Empty(filter.ProviderReasons);
        Assert.Equal("content_filter", filter.ProviderCode);

        var missing = OpenAIErrors.FromHttp(404, (TimeSpan?)null, Fixture("images/azure-probe-missing-deployment.json"), "azure", "gpt-image-1.5-eu");
        Assert.StartsWith("The API deployment for this resource does not exist.", missing.ProviderMessage, StringComparison.Ordinal);
        Assert.Null(missing.ProviderStatus);   // Azure did not return a type
        Assert.DoesNotContain("Check", missing.ProviderMessage, StringComparison.Ordinal);   // the Ziarno hint is only in Message
        Assert.Contains("Check", missing.Message, StringComparison.Ordinal);

        // A result line of an OpenAI batch (a real 400 response to temperature = 5).
        var line = JsonNode.Parse(File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "batch-openai-errors.jsonl")).First())!;
        var batch = OpenAIErrors.FromHttp(400, (TimeSpan?)null, line["response"]!["body"]!.ToJsonString(), "openai", "gpt-6-luna");
        Assert.Equal(("Invalid 'temperature': decimal above maximum value. Expected a value <= 2.0, but got 5 instead.", "invalid_request_error"),
            (batch.ProviderMessage, batch.ProviderStatus));
    }

    [Fact]
    public void Anthropic_message_and_type_from_a_recorded_error()
    {
        var line = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "batch-anthropic-results.jsonl"))
            .Single(l => l.Contains("\"errored\"", StringComparison.Ordinal));
        var body = JsonNode.Parse(line)!["result"]!["error"]!.ToJsonString();   // {"type":"error","error":{…}}: the shape of an HTTP error of the Messages API
        using var response = new HttpResponseMessage();

        var error = AnthropicErrors.FromHttp(400, response.Headers, body, "anthropic", "claude-haiku-5-5");

        Assert.Equal(LlmErrorKind.InvalidRequest, error.Kind);
        Assert.Equal(("temperature: Extra inputs are not permitted", "invalid_request_error"), (error.ProviderMessage, error.ProviderStatus));
        Assert.Empty(error.ProviderReasons);

        var stream = AnthropicErrors.FromStreamError("overloaded_error", "Overloaded", "anthropic", "claude-haiku-5-5");
        Assert.Equal(("Overloaded", "overloaded_error"), (stream.ProviderMessage, stream.ProviderStatus));
    }

    [Fact]
    public void Without_a_JSON_body_and_for_Ziarno_errors_there_are_no_details()
    {
        var html = GoogleErrors.FromHttp(502, null, "<html>Bad Gateway</html>", "vertex", "gemini-3.8-flash");
        Assert.Null(html.ProviderMessage);
        Assert.Null(html.ProviderStatus);
        Assert.Empty(html.ProviderReasons);

        var own = new LlmException(LlmErrorKind.Timeout, "Ziarno: limit");
        Assert.Null(own.ProviderMessage);
        Assert.Empty(own.ProviderReasons);

        // An empty message and type (for example an intermediary with "message": "") give null, as when they are missing.
        var empty = OpenAIErrors.FromHttp(400, (TimeSpan?)null, """{"error":{"message":"","type":"  ","code":"x"}}""", "openai", "gpt-6-luna");
        Assert.Null(empty.ProviderMessage);
        Assert.Null(empty.ProviderStatus);
    }

    [Fact]
    public void Long_values_are_truncated_without_splitting_a_surrogate_pair()
    {
        var message = new string('a', LlmException.MaxProviderMessageChars - 2) + "😀" + new string('b', 5000);
        var reasons = Enumerable.Range(0, 40).Select(i => $"R{i}").Append(new string('x', 500)).ToList();

        var error = new LlmException(LlmErrorKind.InvalidRequest, "x")
        {
            ProviderMessage = message,
            ProviderStatus = new string('S', 500),
            ProviderReasons = ["", .. reasons],
        };

        Assert.Equal(LlmException.MaxProviderMessageChars - 1, error.ProviderMessage!.Length);   // the emoji (2 chars) does not fit, so it is left out whole
        Assert.EndsWith("a…", error.ProviderMessage, StringComparison.Ordinal);
        Assert.Equal(LlmException.MaxProviderTokenChars, error.ProviderStatus!.Length);
        Assert.Equal(LlmException.MaxProviderReasons, error.ProviderReasons.Count);
        Assert.Equal("R0", error.ProviderReasons[0]);
    }

    // ---- Through the pipeline: retries, failover, model cost ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fields_pass_through_failover_and_retries(bool streaming)
    {
        // Primary model: 503 (retried, then failover); fallback: Vertex without billing (recording). The final exception comes from the fallback.
        await using var busy = new FaultyProvider(FaultyReply.ServerError(503));
        await using var billing = new FaultyProvider(FaultyReply.Status(403, Fixture("images/vertex-count-tokens-billing-disabled.json")));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 1;
            o.Retry.BaseDelayMs = 1;
            o.Retry.MaxDelayMs = 5;
            o.Providers["openai"] = new() { Type = OpenAIProvider.OpenAIType, Endpoint = busy.Url, ApiKey = "k", TimeoutSeconds = 30 };
            o.Providers["gemini"] = new() { Type = GoogleProvider.GeminiApiType, ApiKey = "k", Endpoint = billing.Url + "v1beta", TimeoutSeconds = 30 };
            o.Models["luna"] = new() { Provider = "openai", Model = "gpt-6-luna", Reasoning = "low" };
            o.Models["flash"] = new() { Provider = "gemini", Model = "gemini-3.8-flash", Reasoning = "low" };
            o.Tasks["default"] = new() { Model = "luna", Fallback = ["flash"] };
        }).AddOpenAI().AddGoogle();
        using var host = services.BuildServiceProvider();
        var chat = host.GetRequiredService<IZiarno>().Chat();

        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            if (streaming)
            {
                await foreach (var _ in chat.GetStreamingResponseAsync("Hej", cancellationToken: Ct))
                {
                }
            }
            else
            {
                await chat.GetResponseAsync("Hej", cancellationToken: Ct);
            }
        });

        Assert.Equal(("flash", "gemini", "gemini-3.8-flash"), (error.ModelAlias, error.Provider, error.ProviderModel));
        Assert.Equal(GoogleMessage("images/vertex-count-tokens-billing-disabled.json"), error.ProviderMessage);
        Assert.Equal("PERMISSION_DENIED", error.ProviderStatus);
        Assert.Equal(["BILLING_DISABLED"], error.ProviderReasons);
        Assert.NotEmpty(busy.Requests);   // the primary model first (503), then the fallback
    }

    // ---- No credit at the other providers. The error bodies are documented API shapes, not recordings. ----

    private const string OpenAINoCredit = """{"error":{"message":"You exceeded your current quota","type":"insufficient_quota","code":"credit_balance_exhausted"}}""";
    private const string AnthropicOrganizationLimit = """{"type":"error","error":{"type":"invalid_request_error","message":"You have reached your specified API usage limits. You will regain access on 2027-01-01 at 00:00 UTC."}}""";
    private const string AnthropicWorkspaceLimit = """{"type":"error","error":{"type":"invalid_request_error","message":"You have reached your specified workspace API usage limits. You will regain access on 2027-01-01 at 00:00 UTC."}}""";
    private const string AnthropicTierCap = """{"type":"error","error":{"type":"rate_limit_error","message":"API usage limits reached.","details":{"error_code":"enforced_spend_limit_reached"}}}""";
    private const string AnthropicNoCredit = """{"type":"error","error":{"type":"invalid_request_error","message":"Your credit balance is too low to access the Anthropic API."}}""";
    private const string OpenRouterNoCredit = """{"error":{"code":402,"message":"Insufficient credits"}}""";
    private const string RequestLimit = """{"error":{"message":"Rate limit reached","type":"requests","code":"rate_limit_exceeded"}}""";

    [Theory]
    [InlineData(OpenAIProvider.OpenAIType, 429, OpenAINoCredit, false)]
    [InlineData(OpenAIProvider.OpenAIType, 429, OpenAINoCredit, true)]
    [InlineData("Anthropic", 400, AnthropicNoCredit, false)]
    [InlineData("Anthropic", 400, AnthropicNoCredit, true)]
    [InlineData(OpenAICompatibleProvider.Type, 402, OpenRouterNoCredit, false)]
    [InlineData(OpenAICompatibleProvider.Type, 402, OpenRouterNoCredit, true)]
    [InlineData(OpenAICompatibleProvider.Type, 429, """{"error":{"message":"x","code":"project_spend_limit_exceeded"}}""", false)]
    public async Task No_credit_stops_the_task_at_every_provider(string type, int status, string body, bool streaming)
    {
        await using var primary = new FaultyProvider(FaultyReply.Status(status, body));
        await using var backup = new FaultyProvider(FaultyReply.Status(400, Fixture("azure-content-filter-prompt-jailbreak.json")));
        using var host = ProviderHost(type, primary, backup);
        var ai = host.GetRequiredService<IZiarno>();

        var stopped = await BladCzatu(ai.Chat("extraction"), streaming);

        Assert.Equal(("primary", LlmErrorKind.QuotaExhausted, true), (stopped.ModelAlias, stopped.Kind, stopped.IsProviderBillingFailure));
        Assert.Empty(backup.Requests);

        // Without StopOnBillingFailure, no credit still moves on to the fallback.
        Assert.Equal("backup", (await BladCzatu(ai.Chat("default"), streaming)).ModelAlias);
        Assert.Single(backup.Requests);
    }

    [Theory]
    [InlineData(OpenAIProvider.OpenAIType, RequestLimit)]
    [InlineData("Anthropic", """{"type":"error","error":{"type":"rate_limit_error","message":"This request would exceed your organization's rate limit."}}""")]
    [InlineData(OpenAICompatibleProvider.Type, """{"error":{"code":429,"message":"Rate limit exceeded: free-models-per-day"}}""")]
    public async Task Request_rate_limit_is_not_a_lack_of_credit(string type, string body)
    {
        await using var primary = new FaultyProvider(FaultyReply.Status(429, body));
        await using var backup = new FaultyProvider(FaultyReply.Status(400, Fixture("azure-content-filter-prompt-jailbreak.json")));
        using var host = ProviderHost(type, primary, backup);

        Assert.Equal("backup", (await BladCzatu(host.GetRequiredService<IZiarno>().Chat("extraction"), streaming: false)).ModelAlias);
    }

    [Fact]
    public void No_credit_in_a_stream_event_and_in_a_batch()
    {
        using var openAi = System.Text.Json.JsonDocument.Parse(OpenAINoCredit);
        var error = openAi.RootElement.GetProperty("error");
        const string message = "Your credit balance is too low to access the Anthropic API.";
        Assert.True(OpenAIErrors.FromErrorObject(error, "openai", "gpt-6-luna").IsProviderBillingFailure);
        Assert.True(ChatCompletionsErrors.FromErrorObject(error, "or", "gpt-6-luna").IsProviderBillingFailure);
        Assert.True(AnthropicErrors.FromStreamError("invalid_request_error", message, "anthropic", "claude-haiku-5-5").IsProviderBillingFailure);
        Assert.True(AnthropicErrors.FromBatchError("invalid_request_error", message, "anthropic", "claude-haiku-5-5").IsProviderBillingFailure);
        Assert.False(AnthropicErrors.FromStreamError("rate_limit_error", "limit", "anthropic", "claude-haiku-5-5").IsProviderBillingFailure);
    }

    private static ServiceProvider ProviderHost(string type, FaultyProvider primary, FaultyProvider backup)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["primary"] = new() { Type = type, Endpoint = primary.Url, ApiKey = "k", TimeoutSeconds = 30 };
            o.Providers["backup"] = new() { Type = OpenAIProvider.OpenAIType, Endpoint = backup.Url, ApiKey = "k", TimeoutSeconds = 30 };
            o.Models["primary"] = new() { Provider = "primary", Model = type == "Anthropic" ? "claude-haiku-5-5" : "gpt-6-luna" };
            o.Models["backup"] = new() { Provider = "backup", Model = "gpt-6-luna" };
            o.Tasks["default"] = new() { Model = "primary", Fallback = ["backup"] };
            o.Tasks["extraction"] = new() { Model = "primary", Fallback = ["backup"], StopOnBillingFailure = true };
        }).AddOpenAI().AddAnthropic();
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(400, AnthropicOrganizationLimit, false)]
    [InlineData(400, AnthropicOrganizationLimit, true)]
    [InlineData(400, AnthropicWorkspaceLimit, false)]
    [InlineData(429, AnthropicTierCap, false)]
    [InlineData(429, AnthropicTierCap, true)]
    public async Task Exhausted_Anthropic_spend_limit_is_a_lack_of_credit(int status, string body, bool streaming)
    {
        await using var primary = new FaultyProvider(FaultyReply.Status(status, body));
        await using var backup = new FaultyProvider(FaultyReply.Status(400, Fixture("azure-content-filter-prompt-jailbreak.json")));
        using var host = ProviderHost("Anthropic", primary, backup);
        var ai = host.GetRequiredService<IZiarno>();

        // A task with StopOnBillingFailure stops at the primary model with a clear reason.
        var stopped = await BladCzatu(ai.Chat("extraction"), streaming);
        Assert.Equal(("primary", LlmErrorKind.QuotaExhausted, true), (stopped.ModelAlias, stopped.Kind, stopped.IsProviderBillingFailure));
        Assert.Empty(backup.Requests);

        // An ordinary task moves on to the fallback model (InvalidRequest would stay at the primary one).
        Assert.Equal("backup", (await BladCzatu(ai.Chat("default"), streaming)).ModelAlias);
        Assert.Single(backup.Requests);

        // billing_error without HTTP status 402: a stream event and a batch result.
        Assert.True(AnthropicErrors.FromStreamError("billing_error", "Billing issue", "anthropic", "claude-haiku-5-5").IsProviderBillingFailure);
        Assert.True(AnthropicErrors.FromBatchError("billing_error", "Billing issue", "anthropic", "claude-haiku-5-5").IsProviderBillingFailure);
    }

    [Fact]
    public void The_word_fallback_in_the_provider_name_is_not_a_rejection_of_the_fallbacks_parameter()
    {
        using var response = new HttpResponseMessage();
        LlmException Error(string message) => AnthropicErrors.FromHttp(400, response.Headers,
            new JsonObject
            {
                ["type"] = "error",
                ["error"] = new JsonObject { ["type"] = "invalid_request_error", ["message"] = message },
            }.ToJsonString(),
            "anthropic-fallback", "claude-haiku-5-5");

        Assert.False(AnthropicErrors.IsFallbackRejected(Error("temperature: Extra inputs are not permitted")));
        Assert.True(AnthropicErrors.IsFallbackRejected(Error("fallbacks: Extra inputs are not permitted")));
    }
}
