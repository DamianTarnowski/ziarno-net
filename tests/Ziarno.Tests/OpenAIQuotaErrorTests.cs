using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.OpenAI;
using Ziarno.Pipeline;
using Ziarno.Providers;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Billing classification and the failover boundary, without models. The error object comes from a Batch API recording; only its code is
/// changed, and the HTTP/SSE envelopes are technical fault injection, not a recording of a quota error. The success text and the fragment
/// visible before the failure come from unmodified Responses API recordings.
/// </summary>
public sealed class OpenAIQuotaErrorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly string[] QuotaCodes =
    [
        "credit_balance_exhausted", "project_spend_limit_exceeded",
        "organization_spend_limit_exceeded", "organization_usage_limit_exceeded",
    ];

    private static readonly string[] ErrorPaths = ["http", "object", "response", "response.failed", "error", "flat-error"];

    public static TheoryData<string, string> QuotaCases() => Cases(ErrorPaths);
    public static TheoryData<string, string> FilterCases() => Cases(["http", "object", "response", "response.failed", "error"]);
    public static TheoryData<string, string> ProtocolCases() => Cases(["http", "response.failed", "error"]);
    public static TheoryData<string, string> VisibleOutputCases() => Cases(["response.failed", "error"]);

    private static TheoryData<string, string> Cases(string[] paths)
    {
        var cases = new TheoryData<string, string>();
        foreach (var code in QuotaCodes)
        {
            foreach (var path in paths)
            {
                cases.Add(code, path);
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(QuotaCases))]
    public void Billing_code_is_permanent_without_an_invented_reset_at(string code, string path)
    {
        var error = ParseError(path, RecordedError(code));

        Assert.Equal(LlmErrorKind.QuotaExhausted, error.Kind);
        Assert.Equal(code, error.ProviderCode);
        Assert.Equal("main", error.Provider);
        Assert.False(error.IsTransient);
        Assert.False(RetryPolicy.ShouldRetry(error, 0, new() { MaxRetries = 3 }, out _));
        Assert.Null(error.QuotaResetAt);
    }

    [Theory]
    [MemberData(nameof(FilterCases))]
    public void Explicit_filter_type_takes_precedence_over_the_billing_code(string code, string path)
    {
        // Contradictory technical metadata checks the precedence of the filter, not the behavior of a model.
        var metadata = RecordedError(code);
        metadata["type"] = "content_filter";

        var error = ParseError(path, metadata);

        Assert.Equal(LlmErrorKind.ContentFiltered, error.Kind);
        Assert.Equal(code, error.ProviderCode);
        Assert.False(error.IsTransient);
    }

    [Theory]
    [MemberData(nameof(ProtocolCases))]
    public async Task Quota_before_any_output_goes_to_the_fallback_without_a_retry(string code, string path)
    {
        await using var main = new FaultyProvider(ErrorReply(path, RecordedError(code)));
        await using var backup = new FaultyProvider(Success(path));
        await using var host = Build(main, backup);
        var ai = host.GetRequiredService<IZiarno>();

        var response = await Complete(ai.Chat(), streaming: path != "http");

        Assert.Equal("backup", response.GetModelAlias());
        Assert.False(string.IsNullOrWhiteSpace(response.Text));
        Assert.Single(main.Requests);
        Assert.Single(backup.Requests);
        Assert.Equal((1, 1), (main.Connections, backup.Connections));
        var state = Assert.Single(ai.ModelStatuses(), s => s.Model == "main");
        Assert.Equal(LlmErrorKind.QuotaExhausted, state.LastErrorKind);
        Assert.Equal(ModelState.Skipped, state.State);
    }

    [Theory]
    [MemberData(nameof(VisibleOutputCases))]
    public async Task Quota_after_visible_text_does_not_retry_and_does_not_append_the_fallback(string code, string path)
    {
        var events = Fixture("responses-text-stream.sse").ReplaceLineEndings("\n")
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        // The fifth original event contains the first text fragment, "Wars". No new model text is created.
        var prefix = string.Join("\n\n", events.Take(5)) + "\n\n";
        await using var main = new FaultyProvider(FaultyReply.Stream(prefix + ErrorSse(path, RecordedError(code))));
        await using var backup = new FaultyProvider(Success(path));
        await using var host = Build(main, backup);
        var text = new StringBuilder();

        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var update in host.GetRequiredService<IZiarno>().Chat()
                .GetStreamingResponseAsync("Jaka jest stolica Polski?", cancellationToken: Ct))
            {
                text.Append(update.Text);
            }
        });

        Assert.Equal("Wars", text.ToString());
        Assert.Equal(LlmErrorKind.QuotaExhausted, error.Kind);
        Assert.Equal(code, error.ProviderCode);
        Assert.Single(main.Requests);
        Assert.Empty(backup.Requests);
        Assert.Equal((1, 0), (main.Connections, backup.Connections));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Temporary_limit_is_still_retried(bool streaming)
    {
        var path = streaming ? "error" : "http";
        await using var main = new FaultyProvider(ErrorReply(path, RecordedError("rate_limit_exceeded")), Success(path));
        await using var host = Build(main);

        var response = await Complete(host.GetRequiredService<IZiarno>().Chat(), streaming);

        Assert.False(string.IsNullOrWhiteSpace(response.Text));
        Assert.Equal("main", response.GetModelAlias());
        Assert.Equal(2, main.Requests.Count);
        Assert.Equal(2, main.Connections);
        Assert.Equal(LlmErrorKind.RateLimited, ParseError(path, RecordedError("rate_limit_exceeded")).Kind);
    }

    [Theory]
    [InlineData("future_quota_code")]
    [InlineData("CREDIT_BALANCE_EXHAUSTED")]
    [InlineData("credit_balance_exhausted_suffix")]
    public async Task Unknown_code_is_not_guessed_and_does_not_trigger_the_fallback(string code)
    {
        var metadata = RecordedError(code);
        foreach (var path in ErrorPaths.Where(p => p != "http"))
        {
            Assert.Equal(LlmErrorKind.Unknown, ParseError(path, metadata).Kind);
        }

        // HTTP 429 without a known code still keeps the general throttling classification.
        Assert.Equal(LlmErrorKind.RateLimited, ParseError("http", metadata).Kind);
        await using var main = new FaultyProvider(ErrorReply("error", metadata));
        await using var backup = new FaultyProvider(Success("error"));
        await using var host = Build(main, backup);

        var error = await Assert.ThrowsAsync<LlmException>(() => Complete(host.GetRequiredService<IZiarno>().Chat(), streaming: true));

        Assert.Equal(LlmErrorKind.Unknown, error.Kind);
        Assert.Equal(code, error.ProviderCode);
        Assert.Single(main.Requests);
        Assert.Empty(backup.Requests);
    }

    [Fact]
    public void Existing_insufficient_quota_and_filter_by_code_stay_compatible()
    {
        foreach (var path in ErrorPaths)
        {
            Assert.Equal(LlmErrorKind.QuotaExhausted, ParseError(path, RecordedError("insufficient_quota")).Kind);
            Assert.Equal(LlmErrorKind.ContentFiltered, ParseError(path, RecordedError("content_filter")).Kind);
        }
    }

    private static LlmException ParseError(string path, JsonObject error)
    {
        if (path == "http")
        {
            return OpenAIErrors.FromHttp(429, TimeSpan.Zero, ErrorBody(error), "main", "gpt-6.1-sol-eu");
        }

        if (path == "object")
        {
            using var document = JsonDocument.Parse(error.ToJsonString());
            return OpenAIErrors.FromErrorObject(document.RootElement, "main", "gpt-6.1-sol-eu");
        }

        if (path == "response")
        {
            using var document = JsonDocument.Parse(new JsonObject { ["status"] = "failed", ["error"] = error.DeepClone() }.ToJsonString());
            return Assert.Throws<LlmException>(() => ResponsesParser.Parse(document.RootElement, "main", "gpt-6.1-sol-eu"));
        }

        var state = new ResponsesStreamState("main", "gpt-6.1-sol-eu");
        return Assert.Throws<LlmException>(() => state.Apply(ErrorEvent(path, error).ToJsonString()).ToList());
    }

    private static JsonObject RecordedError(string code)
    {
        var recorded = JsonNode.Parse(Fixture("batch-openai-errors.jsonl"))!;
        var error = recorded["response"]!["body"]!["error"]!.DeepClone().AsObject();
        error["code"] = code;
        return error;
    }

    private static string ErrorBody(JsonObject error) => new JsonObject { ["error"] = error.DeepClone() }.ToJsonString();

    private static JsonObject ErrorEvent(string path, JsonObject error) => path switch
    {
        "response.failed" => new() { ["type"] = "response.failed", ["response"] = new JsonObject { ["error"] = error.DeepClone() } },
        "error" => new() { ["type"] = "error", ["error"] = error.DeepClone() },
        "flat-error" => FlatError(error),
        _ => throw new ArgumentOutOfRangeException(nameof(path)),
    };

    private static JsonObject FlatError(JsonObject error)
    {
        var result = error.DeepClone().AsObject();
        result["type"] = "error";
        return result;
    }

    private static string ErrorSse(string path, JsonObject error) =>
        $"event: {(path == "response.failed" ? "response.failed" : "error")}\ndata: {ErrorEvent(path, error).ToJsonString()}\n\n";

    private static FaultyReply ErrorReply(string path, JsonObject error) => path == "http"
        ? FaultyReply.Status(429, ErrorBody(error), retryAfter: TimeSpan.Zero)
        : FaultyReply.Stream(ErrorSse(path, error));

    private static FaultyReply Success(string path) => FaultyReply.FromFile(Path.Combine(AppContext.BaseDirectory, "Fixtures",
        path == "http" ? "responses-cache-write.json" : "responses-text-stream.sse"));

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static Task<ChatResponse> Complete(IChatClient chat, bool streaming) => streaming
        ? chat.GetStreamingResponseAsync("Jaka jest stolica Polski?", cancellationToken: Ct).ToChatResponseAsync(Ct)
        : chat.GetResponseAsync("Jaka jest stolica Polski?", cancellationToken: Ct);

    private static ServiceProvider Build(FaultyProvider main, FaultyProvider? backup = null, Action<ZiarnoOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 2;
            o.Retry.BaseDelayMs = 1;
            o.Retry.MaxDelayMs = 5;
            o.Tools.EmptyTurnNudge = null;
            o.Providers["main"] = new() { Type = "OpenAI", Endpoint = main.Url, ApiKey = "syntetyczny", TimeoutSeconds = 10 };
            o.Models["main"] = new() { Provider = "main", Model = "gpt-6.1-sol-eu", Reasoning = "low" };
            o.Tasks["default"] = new() { Model = "main", MaxToolRounds = 1, EmptyTurnNudge = null };
            if (backup is not null)
            {
                o.Providers["backup"] = new() { Type = "OpenAI", Endpoint = backup.Url, ApiKey = "syntetyczny", TimeoutSeconds = 10 };
                o.Models["backup"] = new() { Provider = "backup", Model = "gpt-6.1-sol-eu", Reasoning = "low" };
                o.Tasks["default"].Fallback = ["backup"];
            }

            configure?.Invoke(o);
        }).AddOpenAI();
        foreach (var name in new[] { "main", "backup" })
        {
            services.AddHttpClient(ProviderContext.HttpClientNameFor(name))
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
        }

        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Content_filter_moves_to_the_fallback_but_the_main_model_stays_available()
    {
        var filtered = FaultyReply.Status(400, Fixture("azure-content-filter-prompt-jailbreak.json"));
        await using var main = new FaultyProvider(filtered, filtered, filtered, Success("http"));
        await using var backup = new FaultyProvider(Success("http"));
        await using var host = Build(main, backup, o => o.Failover.OnContentFilter = true);
        var chat = host.GetRequiredService<IZiarno>().Chat();

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal("backup", (await Complete(chat, streaming: false)).GetModelAlias());
        }

        Assert.Equal("main", (await Complete(chat, streaming: false)).GetModelAlias());
        Assert.Equal((4, 3), (main.Requests.Count, backup.Requests.Count));
    }
}
