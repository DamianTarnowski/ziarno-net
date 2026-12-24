using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.OpenAI;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// The configuration chooses the model and the way of reading the answer: compliance, prices and the parser follow it, so the raw request
/// fields of the application may not replace them.
/// </summary>
public sealed class RawRequestFieldsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServiceProvider Host(string type, FaultyProvider server)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["main"] = new() { Type = type, Endpoint = server.Url + (type is "Ollama" or "Anthropic" ? "" : "v1"), ApiKey = "offline-fixture" };
            o.Models["model"] = new() { Provider = "main", Model = "configured-model" };
            o.Tasks["default"] = new() { Model = "model" };
        }).AddOpenAI().AddAnthropic().AddGoogle().AddOllama();
        return services.BuildServiceProvider();
    }

    public static TheoryData<string, string, bool> Fields()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var type in new[] { "Ollama", "OpenAI", "OpenAICompatible", "Anthropic", "GeminiApi" })
        {
            data.Add(type, """{"model":"another-model"}""", false);
            data.Add(type, """{"model":null}""", true);
            data.Add(type, """{"stream":true}""", false);
            data.Add(type, """{"stream":null}""", true);
        }

        data.Add("Ollama", """{"Model":"another-model"}""", false);   // its server reads field names without regard to case
        return data;
    }

    [Theory, MemberData(nameof(Fields))]
    public async Task Raw_model_and_stream_are_refused_before_anything_is_sent(string type, string raw, bool streaming)
    {
        await using var server = new FaultyProvider(FaultyReply.Status(500));
        await using var host = Host(type, server);
        var chat = host.GetRequiredService<IZiarno>().Chat();
        var options = new ChatOptions { RawRepresentationFactory = _ => JsonNode.Parse(raw) };

        var error = await Assert.ThrowsAsync<LlmException>(() => streaming
            ? chat.GetStreamingResponseAsync("Question", options, Ct).ToChatResponseAsync(Ct)
            : chat.GetResponseAsync("Question", options, Ct));

        Assert.Equal(LlmErrorKind.InvalidRequest, error.Kind);
        Assert.Contains($"'{JsonNode.Parse(raw)!.AsObject().Single().Key}'", error.Message, StringComparison.Ordinal);
        Assert.Contains("configuration", error.Message, StringComparison.Ordinal);
        Assert.Empty(server.Requests);
    }

    [Theory]
    [InlineData("Ollama")]
    [InlineData("OpenAI")]
    [InlineData("OpenAICompatible")]
    [InlineData("Anthropic")]
    [InlineData("GeminiApi")]
    public async Task Other_raw_fields_are_sent(string type)
    {
        await using var server = new FaultyProvider(FaultyReply.Status(400));
        await using var host = Host(type, server);
        var options = new ChatOptions { RawRepresentationFactory = _ => new JsonObject { ["new_field"] = 7 } };

        await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Chat().GetResponseAsync("Question", options, Ct));

        Assert.Equal(7, (int?)JsonNode.Parse(Assert.Single(server.Bodies))!["new_field"]);
    }

    [Theory, InlineData("""{"model":"another-model"}"""), InlineData("""{"model":null}""")]
    public void Raw_model_of_an_OpenAI_voice_session_is_refused(string raw)
    {
        var options = new RealtimeSessionOptions { RawRepresentationFactory = () => JsonNode.Parse(raw) };

        var error = Assert.Throws<LlmException>(() => OpenAIRealtimeProtocol.SessionUpdate(options));

        Assert.Equal(LlmErrorKind.InvalidRequest, error.Kind);
        Assert.Contains("'model'", error.Message, StringComparison.Ordinal);
    }
}
