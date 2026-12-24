using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Google;
using Ziarno.OpenAI;
using Ziarno.Providers;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Errors written by the parsers never quote the response: a successful response holds the model's answer, and exceptions reach logs and
/// model health. The size and the position of the fault stay. The marker text stands for an answer and has no meaning of its own.
/// </summary>
public sealed class ResponseTextInErrorsTests
{
    private const string Private = "PRIVATE-ANSWER";

    // Text that is not JSON from its first letter: System.Text.Json quotes the rest of the buffer for an invalid literal.
    private const string Literal = "t" + Private;
    private const string Cut = "{\"output\":[{\"type\":\"message\",\"text\":\"" + Private;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void AssertClean(LlmException error)
    {
        Assert.DoesNotContain(Private, error.ToString(), StringComparison.Ordinal);
        Assert.Contains("length ", error.Message, StringComparison.Ordinal);
        var json = Assert.IsType<JsonException>(error.InnerException);
        Assert.NotNull(json.LineNumber);
    }

    [Theory, InlineData(Cut), InlineData(Literal), InlineData("{\"a\": " + Literal + "}")]
    public void Shared_response_parser(string payload)
    {
        AssertClean(Assert.Throws<LlmException>(() => ProviderHttp.ParseJson(payload, "main", "m", root => root.Clone())));
        AssertClean(Assert.Throws<LlmException>(() => ProviderHttp.ParseStreamEvent(payload, "main", "m", data =>
        {
            using var document = JsonDocument.Parse(data);
            return new[] { document.RootElement.Clone() };
        })));
    }

    [Fact]
    public void Text_that_is_JSON_inside_a_field_of_the_response()
    {
        var error = Assert.Throws<LlmException>(() => ProviderHttp.ParseJson("{\"inner\":\"" + Literal + "\"}", "main", "m", root =>
        {
            using var inner = JsonDocument.Parse(root.GetProperty("inner").GetString()!);
            return inner.RootElement.Clone();
        }));

        Assert.IsType<JsonException>(error.InnerException);
        Assert.DoesNotContain(Private, error.ToString(), StringComparison.Ordinal);
    }

    [Theory, InlineData("{" + Literal), InlineData("{\"a\": " + Literal + "}")]
    public void Stream_parsers(string data)
    {
        AssertClean(Assert.Throws<LlmException>(() => new ResponsesStreamState("main", "m").Apply(data).ToList()));
        AssertClean(Assert.Throws<LlmException>(() => new AnthropicStreamState("main", "m", () => "id").Apply(data).ToList()));
        AssertClean(Assert.Throws<LlmException>(() => new GeminiStreamState("main", "m").Apply(data).ToList()));
    }

    [Theory, InlineData(Literal), InlineData(Cut), InlineData("{\"text\":\"" + Private + "\"}")]
    public void Token_count_parsers(string payload)
    {
        foreach (var parse in new Func<string, string, string, long>[]
        {
            OpenAITokenCountProvider.Parse, AnthropicTokenCountProvider.Parse, GeminiTokenCountProvider.Parse,
        })
        {
            var error = Assert.Throws<LlmException>(() => parse(payload, "main", "m"));
            Assert.Equal(LlmErrorKind.ServerError, error.Kind);
            Assert.DoesNotContain(Private, error.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Image_parsers()
    {
        AssertClean(Assert.Throws<LlmException>(() => OpenAIImageGenerator.Parse(Literal, "main", "m")));
        using var refused = JsonDocument.Parse(
            "{\"candidates\":[{\"finishReason\":\"STOP\",\"content\":{\"parts\":[{\"text\":\"" + Private + "\"}]}}]}");
        var error = Assert.Throws<LlmException>(() => GeminiImageGenerator.Parse(refused.RootElement, "main", "m"));
        Assert.DoesNotContain(Private, error.ToString(), StringComparison.Ordinal);
        Assert.Contains("only text", error.Message, StringComparison.Ordinal);
    }

    [Theory, InlineData("200"), InlineData("0"), InlineData("null")]
    public async Task Batch_line_without_a_usable_response(string status)
    {
        var line = "{\"custom_id\":\"a\",\"response\":{\"status_code\":" + status + ",\"body\":\"" + Private + "\"}}";
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(line));

        var result = Assert.Single(await OpenAIBatchProvider.ParseResultsAsync(stream, "main", "m", Ct));

        Assert.Equal(LlmErrorKind.ServerError, result.Error!.Kind);
        Assert.DoesNotContain(Private, result.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Model_health_keeps_no_response_text()
    {
        await using var server = new FaultyProvider(FaultyReply.Body(Cut));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["main"] = new() { Type = "OpenAI", Endpoint = server.Url, ApiKey = "offline-fixture", TimeoutSeconds = 10 };
            o.Models["main"] = new() { Provider = "main", Model = "test-model" };
            o.Tasks["default"] = new() { Model = "main" };
        }).AddOpenAI();
        using var host = services.BuildServiceProvider();
        var ai = host.GetRequiredService<IZiarno>();

        AssertClean(await Assert.ThrowsAsync<LlmException>(() => ai.Chat().GetResponseAsync("x", cancellationToken: Ct)));

        var status = Assert.Single(ai.ModelStatuses());
        Assert.NotNull(status.LastError);
        Assert.DoesNotContain(Private, status.LastError, StringComparison.Ordinal);
    }
}
