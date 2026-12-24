using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Batch;
using Ziarno.Extraction;
using Ziarno.Generation;
using Ziarno.Google;
using Ziarno.OpenAI;
using Ziarno.Providers;
using Ziarno.Testing;
using Ziarno.Tools;
using Ziarno.Verification;

#pragma warning disable MEAI001

namespace Ziarno.Tests;

/// <summary>Small promises of the public API that are easy to break: copies of options, saved responses, cultures, letters with separate accents, billing errors.</summary>
public sealed class DetailContractTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Clone_keeps_the_fields_of_Ziarno_options()
    {
        // ConfigureOptions of Microsoft.Extensions.AI calls Clone before every request.
        ImageGenerationOptions image = new ZiarnoImageGenerationOptions { Quality = "high" };
        Assert.Equal("high", Assert.IsType<ZiarnoImageGenerationOptions>(image.Clone()).Quality);

        TextToSpeechOptions voice = new ZiarnoTextToSpeechOptions { Instructions = "calmly", VoiceId = "marin" };
        var copy = Assert.IsType<ZiarnoTextToSpeechOptions>(voice.Clone());
        Assert.Equal(("calmly", "marin"), (copy.Instructions, copy.VoiceId));

        SpeechToTextOptions heard = new ZiarnoSpeechToTextOptions { Prompt = "names: Ziarno", MediaType = "audio/wav", SpeechLanguage = "pl", AdditionalProperties = new() { ["a"] = 1 } };
        var transcription = Assert.IsType<ZiarnoSpeechToTextOptions>(heard.Clone());
        Assert.Equal(("names: Ziarno", "audio/wav", "pl"), (transcription.Prompt, transcription.MediaType, transcription.SpeechLanguage));
        Assert.NotSame(heard.AdditionalProperties, transcription.AdditionalProperties);
    }

    [Fact]
    public void Response_from_a_cache_still_has_its_cost_currency_and_model()
    {
        var live = new ChatResponse(new ChatMessage(ChatRole.Assistant, "x"))
        {
            AdditionalProperties = new() { [ZiarnoKeys.Cost] = 0.0123m, [ZiarnoKeys.Currency] = "USD", [ZiarnoKeys.Model] = "haiku" },
        };
        var saved = JsonSerializer.Deserialize<ChatResponse>(JsonSerializer.Serialize(live, AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!;

        Assert.Equal((0.0123m, "USD", "haiku"), (saved.GetCost(), saved.GetCurrency(), saved.GetModelAlias()));
        Assert.Equal((live.GetCost(), live.GetCurrency(), live.GetModelAlias()), (saved.GetCost(), saved.GetCurrency(), saved.GetModelAlias()));
        Assert.Null(new ChatResponse().GetCurrency());
    }

    private enum Priority
    {
        Low = 1,
        High = 2,
    }

    /// <summary>In Swedish a negative number starts with U+2212, and in Thai the year is 2569.</summary>
    [Fact]
    public void Culture_of_the_server_does_not_change_checks_of_enums_and_dates()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("sv-SE");
            var tool = AIFunctionFactory.Create((Priority priority) => priority.ToString(), "set_priority");
            var arguments = new Dictionary<string, object?> { ["priority"] = JsonDocument.Parse("-1").RootElement.Clone() };
            Assert.NotNull(ToolArgumentValues.Find(tool, arguments));

            CultureInfo.CurrentCulture = new CultureInfo("th-TH");
            var issue = Assert.Single(ExtractionChecks.PlausibleDate("due", new DateOnly(2027, 3, 1), new DateOnly(2026, 12, 24)));
            Assert.Contains("2027-03-01", issue.Message, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    /// <summary>Text copied from some PDF files has the accents as separate characters. Checks must not depend on Unicode data that a trimmed application lacks.</summary>
    [Fact]
    public void Letters_with_separate_accents_are_the_same_letters()
    {
        const string Text = "Zażółć gęślą jaźń, Čapek, Ñandú, Dvořák, Müller";
        var decomposed = Text.Normalize(NormalizationForm.FormD);
        Assert.NotEqual(Text, decomposed);
        Assert.Equal(Text, ComposedLetters.Join(decomposed));
        Assert.Same(Text, ComposedLetters.Join(Text));

        var source = "Umowa: " + "Wykonawca płaci karę umowną za każdy dzień zwłoki".Normalize(NormalizationForm.FormD) + ". Koniec.";
        var check = AnswerVerifier.VerifyEvidence("Wykonawca płaci karę umowną za każdy dzień zwłoki", [], [new SourcePage(1, source)]);
        Assert.True(check.Verified);
    }

    [Fact]
    public void Result_that_JSON_cannot_write_is_not_reported_as_a_failed_tool()
    {
        var text = ZiarnoJson.ToolResultToString(typeof(string));
        Assert.StartsWith("The tool completed without an error.", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"$type":"text","value":"Order 42 confirmed"}""", "Order 42 confirmed")]   // a type of the application
    [InlineData("""{"$type":"text","text":"Order 42"}""", "Order 42")]
    [InlineData("""{"$type":"uri","uri":"https://example.com/a.pdf","mediaType":"application/pdf"}""", "[application/pdf file at https://example.com/a.pdf, content not attached]")]
    public void Saved_result_of_a_tool_is_content_only_when_it_has_the_field_of_that_content(string saved, string expected)
    {
        var text = ZiarnoJson.ToolResultToString(JsonDocument.Parse(saved).RootElement);
        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.Equal(saved.Contains("value", StringComparison.Ordinal), text.Contains("$type", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(400, """{"error":{"message":"Billing hard limit has been reached","type":"invalid_request_error","code":"billing_hard_limit_reached"}}""")]
    [InlineData(429, """{"error":{"message":"You exceeded your current quota","type":"insufficient_quota","code":"insufficient_quota"}}""")]
    [InlineData(403, """{"error":{"message":"Spend limit","type":"invalid_request_error","code":"organization_spend_limit_exceeded"}}""")]
    public void OpenAI_billing_limit_is_exhausted_quota_with_every_status(int status, string body) =>
        Assert.Equal(LlmErrorKind.QuotaExhausted, OpenAIErrors.FromHttp(status, (TimeSpan?)null, body, "openai", "gpt-6-luna").Kind);

    [Theory]
    [InlineData("Your project has exceeded its monthly spending cap.", LlmErrorKind.QuotaExhausted)]
    [InlineData("Your prepayment credits are depleted.", LlmErrorKind.QuotaExhausted)]
    [InlineData("Your prepaid credits are exhausted.", LlmErrorKind.QuotaExhausted)]
    [InlineData("Resource has been exhausted (e.g. check quota).", LlmErrorKind.RateLimited)]
    public void Gemini_spending_cap_is_exhausted_quota(string message, LlmErrorKind expected)
    {
        var body = JsonSerializer.Serialize(new { error = new { code = 429, message, status = "RESOURCE_EXHAUSTED" } });
        var error = GoogleErrors.FromHttp(429, null, body, "gemini", "gemini-3.8-flash");
        Assert.Equal(expected, error.Kind);
        Assert.Equal(expected == LlmErrorKind.QuotaExhausted, error.IsProviderBillingFailure);
    }

    private sealed class Invoice
    {
        public string Number { get; set; } = "";
    }

    /// <summary>A misspelled second task must not wait for the first bad reading, which is already paid for.</summary>
    [Fact]
    public async Task Misspelled_task_of_an_extraction_or_a_critic_stops_before_the_first_paid_call()
    {
        await using var provider = new FaultyProvider(FaultyReply.ServerError(500));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["p"] = new() { Type = "Anthropic", Endpoint = provider.Url, ApiKey = "offline-fixture" };
            o.Models["m"] = new() { Provider = "p", Model = "claude-haiku-5-5" };
            o.Tasks["read"] = new() { Model = "m" };
        }).AddAnthropic();
        await using var host = services.BuildServiceProvider();
        var ai = host.GetRequiredService<IZiarno>();

        await Assert.ThrowsAnyAsync<Exception>(() => ai.ExtractAsync<Invoice>([new ChatMessage(ChatRole.User, "text")], static _ => [], AIJsonUtilities.DefaultOptions, new ExtractionOptions { Tasks = ["read", "second-opinon"] }, Ct));
        await Assert.ThrowsAnyAsync<Exception>(() => ai.GenerateAsync([new ChatMessage(ChatRole.User, "text")], AIJsonUtilities.DefaultOptions, new GenerationOptions<Invoice> { Task = "read", CriticTask = "critc", Validate = static _ => [] }, Ct));

        Assert.Equal(0, provider.Connections);
    }

    [Fact]
    public void Empty_configuration_is_a_warning_and_a_missing_result_is_not_a_success()
    {
        Assert.Contains(ZiarnoCatalog.Build(new ZiarnoOptions(), ["OpenAI"]).Warnings, w => w.Contains("no providers, models or tasks", StringComparison.Ordinal));

        Assert.Equal(BatchItemOutcome.Unknown, default(BatchItemOutcome));
        Assert.Equal(CrossCheckStatus.Unknown, default(CrossCheckStatus));
        Assert.Equal(SpanVerificationStatus.Unknown, default(SpanVerificationStatus));
        Assert.Equal(EvidenceLocation.Unknown, default(EvidenceLocation));
    }
}
