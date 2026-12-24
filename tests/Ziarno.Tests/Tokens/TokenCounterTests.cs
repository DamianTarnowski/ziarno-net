using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Ziarno.Anthropic;
using Ziarno.Budgets;
using Ziarno.Google;
using Ziarno.OpenAI;
using Ziarno.Providers;
using Ziarno.Testing;
using Ziarno.Tokens;

namespace Ziarno.Tests.Tokens;

/// <summary>
/// Token counter. No network: counting endpoints on recordings of real requests and responses (<c>Fixtures/tokens/count-*</c>,
/// accepted by OpenAI, Vertex and Anthropic in December 2026), the provider through <see cref="FaultyProvider"/>, and estimates against the
/// providers' counts from the corpus measurement (<c>Fixtures/tokens/token-measurements.json</c>).
/// </summary>
public sealed class TokenCounterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string Fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(Fixtures, "tokens", name));

    // The same request as the one recorded from the counting endpoints of GPT, Gemini and Claude.
    private static List<ChatMessage> Conversation() => TokenCorpus.Conversation();

    private static ChatOptions LiveOptions(string model) => TokenCorpus.LiveOptions(Fixtures, model);

    private static ProviderContext Context(string name, ProviderOptions options) => new(name, options, new ServiceCollection().BuildServiceProvider());

    [Fact]
    public void OpenAI_counting_body_matches_the_accepted_recording_without_fields_the_endpoint_does_not_take()
    {
        var settings = OpenAISettings.From(Context("openai", new() { Type = "OpenAI", ApiKey = "k" }));
        var options = LiveOptions("gpt-6-luna");
        options.MaxOutputTokens = 500;
        options.Temperature = 0.2f;

        var body = OpenAITokenCountProvider.Body(Conversation(), options, settings, client: null);

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Fixture("count-openai-request.json")), body), body.ToJsonString());
        Assert.DoesNotContain("store", body.Select(p => p.Key));
        Assert.DoesNotContain("max_output_tokens", body.Select(p => p.Key));
        Assert.DoesNotContain("temperature", body.Select(p => p.Key));
    }

    [Fact]
    public void Anthropic_counting_body_matches_the_accepted_recording_without_the_output_limit()
    {
        var settings = AnthropicSettings.From(Context("anthropic", new() { Type = "Anthropic", ApiKey = "k" }));
        var options = LiveOptions("claude-haiku-5-5");

        var body = AnthropicTokenCountProvider.Body(Conversation(), options, settings, client: null);

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Fixture("count-anthropic-request.json")), body), body.ToJsonString());
        Assert.DoesNotContain("max_tokens", body.Select(p => p.Key));
        Assert.DoesNotContain("stream", body.Select(p => p.Key));
    }

    [Fact]
    public void Vertex_counting_body_has_schemas_in_parameters_and_no_declarations_in_NONE_mode()
    {
        var options = LiveOptions("gemini-3.8-flash");

        var body = GeminiTokenCountProvider.Body(Conversation(), options, "vertex", client: null, out var declarations);

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Fixture("count-vertex-request.json")), body), body.ToJsonString());
        Assert.Equal(4, declarations);
        // Application tools (OpenAPI compatible) go in parameters and are counted by Vertex; the weather tool with ["integer","null"] types stays
        // in parametersJsonSchema (Vertex rejects it in parameters with a 400), and the estimate adds its tokens.
        Assert.Single(body.ToJsonString().Split("parametersJsonSchema")[1..]);
        Assert.InRange(GeminiTokenCountProvider.EstimatedSchemaTokens(body), 10, 80);
        Assert.DoesNotContain("generationConfig", body.Select(p => p.Key));

        options.ToolMode = ChatToolMode.None;   // the last round after the tool limit: Vertex does not count declarations then
        var none = GeminiTokenCountProvider.Body(Conversation(), options, "vertex", client: null, out var noneDeclarations);
        Assert.Equal(0, noneDeclarations);
        Assert.DoesNotContain("tools", none.Select(p => p.Key));
    }

    [Fact]
    public void OpenAPI_compatible_schema_for_the_Vertex_parameters_field()
    {
        Assert.True(GeminiTokenCountProvider.FitsOpenApiSchema(JsonNode.Parse(
            """{"type":"object","properties":{"a":{"type":"string","enum":["x","y"]},"b":{"anyOf":[{"type":"integer"},{"type":"string"}]}},"required":["a"],"additionalProperties":false}""")));
        Assert.False(GeminiTokenCountProvider.FitsOpenApiSchema(JsonNode.Parse("""{"type":"object","properties":{"a":{"type":["string","null"]}}}""")));
        Assert.False(GeminiTokenCountProvider.FitsOpenApiSchema(JsonNode.Parse("""{"type":"object","properties":{"a":{"$ref":"#/$defs/x"}},"$defs":{"x":{"type":"string"}}}""")));
        Assert.False(GeminiTokenCountProvider.FitsOpenApiSchema(JsonNode.Parse("""{"oneOf":[{"type":"string"},{"type":"integer"}]}""")));
    }

    [Fact]
    public void Counting_response_parsers_on_recordings()
    {
        Assert.Equal(477, OpenAITokenCountProvider.Parse(Fixture("count-openai-response.json"), "openai", "gpt-6-luna"));
        Assert.Equal(1301, AnthropicTokenCountProvider.Parse(Fixture("count-anthropic-response.json"), "anthropic", "claude-haiku-5-5"));
        Assert.Equal(369, GeminiTokenCountProvider.Parse(Fixture("count-vertex-response.json"), "vertex", "gemini-3.8-flash"));
        var error = Assert.Throws<LlmException>(() => OpenAITokenCountProvider.Parse("<html>bad gateway</html>", "openai", "gpt-6-luna"));
        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
    }

    [Fact]
    public async Task CountAsync_on_an_unexpected_error_gives_an_estimate_with_model_calibration_instead_of_an_exception()
    {
        var recorded = Fixture("count-anthropic-response.json");
        await using var server = new FaultyProvider(
            FaultyReply.Drop(), FaultyReply.Body(recorded), FaultyReply.Body(recorded), FaultyReply.Body(recorded), FaultyReply.Drop());
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["anthropic"] = new() { Type = "Anthropic", Endpoint = server.Url, ApiKey = "nieistotny", TimeoutSeconds = 5 };
            o.Models["haiku"] = new() { Provider = "anthropic", Model = "claude-haiku-5-5" };
            o.Tasks["default"] = new() { Model = "haiku" };
        }).AddAnthropic();
        await using var host = services.BuildServiceProvider();
        var counter = host.GetRequiredService<IZiarno>().ModelTokens("haiku");
        var messages = Conversation();

        var dropped = await counter.CountAsync(messages, cancellationToken: Ct);
        Assert.Equal((false, TokenCountMethod.Ratio), (dropped.Exact, dropped.Method));
        Assert.NotNull(dropped.FallbackReason);

        // The provider's count calibrates the Claude estimate (ratios): the recording (1301, a request with tools) against the estimate of the
        // conversation alone gives a ratio above 2, capped at 2; after three counts the fallback estimate is calibrated.
        for (var i = 0; i < 3; i++)
        {
            var exact = await counter.CountAsync(messages, cancellationToken: Ct);
            Assert.Equal((1301L, true), (exact.Tokens, exact.Exact));
        }

        var calibrated = await counter.CountAsync(messages, cancellationToken: Ct);
        Assert.Equal((false, TokenCountMethod.Calibrated), (calibrated.Exact, calibrated.Method));
        Assert.Equal(counter.Estimate(messages).Tokens * 2, calibrated.Tokens);
        Assert.Equal(TokenCountMethod.Ratio, counter.Estimate(messages).Method);   // Estimate stays deterministic
    }

    /// <summary>Plumbing only: a counting endpoint that skips a part of the request.</summary>
    private sealed class PartialCounter(long tokens, long estimated) : ITokenCountProvider
    {
        public Task<ProviderTokenCount> CountInputTokensAsync(IReadOnlyList<ChatMessage> messages, ChatOptions options, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderTokenCount(tokens, estimated));
    }

    [Fact]
    public async Task Count_with_an_estimated_part_is_not_exact_and_does_not_calibrate_the_estimate()
    {
        // Long enough to be a calibration sample.
        List<ChatMessage> messages = [new(ChatRole.User, string.Concat(Enumerable.Repeat("How much does the delivery to another city cost? ", 40)))];
        async Task<(TokenCount Count, double Calibrated)> Run(long estimated)
        {
            var route = new ModelRoute("flash", "vertex", "Vertex", "gemini-3.8-flash", null, null, null, null, null, false, null);
            var estimator = new TokenEstimator(TokenProfile.Gemini, null);
            var plain = estimator.EstimateRequest(messages, new ChatOptions());
            var counter = new ZiarnoTokenCounter(route, estimator, () => new PartialCounter(plain * 2, estimated), null, TimeSpan.FromSeconds(5),
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            TokenCount count = default;
            for (var i = 0; i < 3; i++) count = await counter.CountAsync(messages, cancellationToken: Ct);
            return (count, (double)estimator.EstimateBest(messages, new ChatOptions()).Tokens / plain);
        }

        var (exact, calibrated) = await Run(0);
        Assert.Equal((true, TokenCountMethod.Provider), (exact.Exact, exact.Method));
        Assert.True(calibrated > 1.5);

        var (partial, untouched) = await Run(25);
        Assert.Equal((false, TokenCountMethod.ProviderWithEstimate, exact.Tokens), (partial.Exact, partial.Method, partial.Tokens));
        Assert.Null(partial.FallbackReason);
        Assert.Equal(1, untouched, 3);
    }

    [Theory, InlineData("[]"), InlineData("\"text\"")]
    public void Counting_response_that_is_not_an_object_is_a_provider_error(string payload)
    {
        Assert.Equal(LlmErrorKind.ServerError, Assert.Throws<LlmException>(() => OpenAITokenCountProvider.Parse(payload, "p", "m")).Kind);
        Assert.Equal(LlmErrorKind.ServerError, Assert.Throws<LlmException>(() => AnthropicTokenCountProvider.Parse(payload, "p", "m")).Kind);
        Assert.Equal(LlmErrorKind.ServerError, Assert.Throws<LlmException>(() => GeminiTokenCountProvider.Parse(payload, "p", "m")).Kind);
    }

    [Fact]
    public void Polish_weight_recognizes_text_without_diacritics_and_English()
    {
        Assert.Equal(1, TextFeatures.Of("Zażółć gęślą jaźń").PolishWeight);
        Assert.Equal(1, TextFeatures.Of("wbijam w quizy, gdzie to jest").PolishWeight);       // without Polish diacritics: recognized by z/w/y/k/j
        Assert.Equal(0, TextFeatures.Of("Please explain the main causes of the French Revolution").PolishWeight);
        var emoji = TextFeatures.Of("ok 😊");
        Assert.Equal((2L, 1L), (emoji.AsciiLetters, emoji.Other));   // a surrogate pair = one character

        var gpt = new TokenEstimator(TokenProfile.OpenAI, null);
        Assert.True(gpt.EstimateText("Faktura za usługi księgowe w październiku") > gpt.EstimateText("Invoice for accounting services in October"));
    }

    [Fact]
    public void Calibration_is_a_bounded_moving_average_from_three_samples()
    {
        var calibration = new TokenCalibration();
        calibration.Observe(40, 400);    // too short: mostly overhead, skipped
        calibration.Observe(1000, 1500);
        calibration.Observe(1000, 1500);
        Assert.Equal(1, calibration.Factor);   // two samples: no calibration yet
        Assert.Equal(1000, calibration.Apply(1000));

        calibration.Observe(1000, 1500);
        Assert.Equal(1.5, calibration.Factor, 3);
        Assert.Equal(1500, calibration.Apply(1000));

        for (var i = 0; i < 50; i++)
        {
            calibration.Observe(100, 10_000);   // ratio of 100, capped at 2
        }

        Assert.Equal(TokenCalibration.MaxFactor, calibration.Factor, 3);
        calibration.Observe(1000, 1000);
        Assert.Equal(2 + (0.2 * (1 - 2)), calibration.Factor, 3);   // α = 0.2
    }

    [Fact]
    public async Task Validation_unknown_tokenizer_and_out_of_range_ratio_stop_startup()
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["openai"] = new() { Type = "OpenAI", ApiKey = "k" };
            o.Models["luna"] = new() { Provider = "openai", Model = "gpt-6-luna", Tokenizer = "o200k_base" };
            o.Models["dziwny"] = new() { Provider = "openai", Model = "gpt-6-luna", CharsPerToken = 0.1 };
            o.Tasks["default"] = new() { Model = "luna" };
        }).AddOpenAI();   // without AddTokenizers()
        await using var host = services.BuildServiceProvider();

        var error = Assert.Throws<OptionsValidationException>(() => host.GetRequiredService<IOptions<ZiarnoOptions>>().Value);
        Assert.Contains(error.Failures, f => f.Contains("Models:luna:Tokenizer", StringComparison.Ordinal) && f.Contains("IZiarnoTokenizer", StringComparison.Ordinal));
        Assert.Contains(error.Failures, f => f.Contains("Models:dziwny:CharsPerToken", StringComparison.Ordinal));
    }

    [Fact]
    public void Image_prompt_is_estimated_with_the_counter_of_the_provider_family()
    {
        const string prompt = "Ilustracja do lekcji: trójkąt prostokątny z bokami 3, 4 i 5, podpisane kąty i przyprostokątne, styl szkicu ołówkiem.";
        var spec = new Images.ZiarnoImageGenerator.Spec(prompt, [], null, 1, "png", null, null, "low", null, null, null, null, null, null);

        var openai = spec.Estimate(TokenEstimator.ForProviderType("OpenAI"), new Providers.ImageCapabilities(["png"], Quality: true));
        var gemini = spec.Estimate(TokenEstimator.ForProviderType("Vertex"), new Providers.ImageCapabilities(["png"], Resolution: true));

        Assert.Equal(TokenEstimator.ForProviderType("OpenAI").EstimateText(prompt), openai.InputTextTokenCount);
        Assert.Equal(TokenEstimator.ForProviderType("Vertex").EstimateText(prompt), gemini.InputTextTokenCount);
        Assert.True(openai.InputTextTokenCount > (long)Math.Ceiling(prompt.Length / 3.0), "a Polish description has more tokens than \"characters / 3\"");
        Assert.Equal(1_120, openai.OutputTokenCount);   // output image unchanged (low quality)
        Assert.Same(TokenEstimator.Default, TokenEstimator.ForProviderType("Ollama"));
    }

    private sealed class UsageCollector : ILlmUsageSink
    {
        public List<LlmUsageRecord> Records { get; } = [];

        public ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken)
        {
            lock (Records)
            {
                Records.Add(record);
            }

            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task ModelTokens_in_strict_mode_does_not_send_content_outside_the_region()
    {
        await using var server = new FaultyProvider(FaultyReply.Body(Fixture("count-openai-response.json")));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Compliance.Mode = ComplianceMode.Strict;
            o.Compliance.Residency = "eu";
            o.Providers["openai"] = new() { Type = "OpenAI", Endpoint = server.Url + "v1", ApiKey = "nieistotny", TimeoutSeconds = 5 };
            o.Models["luna"] = new() { Provider = "openai", Model = "gpt-6-luna" };                      // no residency, outside the task routes
            o.Models["luna-eu"] = new() { Provider = "openai", Model = "gpt-6-luna", Residency = "eu" };
            o.Tasks["default"] = new() { Model = "luna-eu" };
        }).AddOpenAI();
        await using var host = services.BuildServiceProvider();
        var ai = host.GetRequiredService<IZiarno>();
        Assert.Throws<InvalidOperationException>(() => ai.ChatModel("luna"));   // this path is closed too

        var counter = ai.ModelTokens("luna");
        var count = await counter.CountAsync(Conversation(), cancellationToken: Ct);

        Assert.False(count.Exact);          // a local estimate, not the provider's number
        Assert.Contains("residency", count.FallbackReason, StringComparison.Ordinal);
        Assert.Empty(server.Requests);      // the conversation was not sent
        Assert.True(counter.Estimate(Conversation()).Tokens > 0);
        Assert.True((await ai.ModelTokens("luna-eu").CountAsync(Conversation(), cancellationToken: Ct)).Exact);
    }
}
