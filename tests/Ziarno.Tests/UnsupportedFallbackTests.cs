using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// A fallback model that does not accept the request content (a PDF in Ollama) is neither the answer nor the end of the call: the error of the
/// primary model stays, the next fallback is tried, and with hedging the primary one finishes its answer. No models, only local servers.
/// </summary>
public sealed class UnsupportedFallbackTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static async Task<string> AskAsync(FaultyProvider main, FaultyProvider? spare, double? hedge, bool streaming)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["primary"] = new() { Type = "OpenAI", Endpoint = main.Url, ApiKey = "unused" };
            o.Providers["local"] = new() { Type = "Ollama", Endpoint = "http://127.0.0.1:9" };
            o.Models["primary"] = new() { Provider = "primary", Model = "gpt-6-luna", Reasoning = "low" };
            o.Models["local"] = new() { Provider = "local", Model = "gemma4:26b" };
            List<string> fallback = ["local"];
            if (spare is not null)
            {
                o.Providers["third"] = new() { Type = "OpenAI", Endpoint = spare.Url, ApiKey = "unused" };
                o.Models["third"] = new() { Provider = "third", Model = "gpt-6-luna", Reasoning = "low" };
                fallback.Add("third");
            }

            o.Tasks["default"] = new() { Model = "primary", Fallback = fallback, HedgeAfterSeconds = hedge };
        }).AddOpenAI().AddOllama();
        await using var provider = services.BuildServiceProvider();
        var chat = provider.GetRequiredService<IZiarno>().Chat("default");
        ChatMessage question = new(ChatRole.User, [new TextContent("Summarize the file."), new DataContent("%PDF-1.4"u8.ToArray(), "application/pdf") { Name = "contract.pdf" }]);
        return streaming
            ? (await chat.GetStreamingResponseAsync([question], cancellationToken: Ct).ToChatResponseAsync(Ct)).Text
            : (await chat.GetResponseAsync([question], cancellationToken: Ct)).Text;
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData(5.0, false)]
    [InlineData(5.0, true)]
    public async Task The_error_of_the_primary_model_stays(double? hedge, bool streaming)
    {
        await using var main = new FaultyProvider(FaultyReply.Status(503));

        var error = await Assert.ThrowsAsync<LlmException>(() => AskAsync(main, null, hedge, streaming));

        Assert.Equal(503, (int?)error.StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(5.0)]
    public async Task The_next_fallback_is_tried(double? hedge)
    {
        await using var main = new FaultyProvider(FaultyReply.Status(503));
        await using var spare = new FaultyProvider(FaultyReply.FromFile(Fixture("responses-text-stream.sse")));

        Assert.NotEmpty(await AskAsync(main, spare, hedge, streaming: true));
    }

    /// <summary>The primary model is silent for 1 s and then answers; the fallback started after 0.1 s and does not support the file: the primary answer must not be lost.</summary>
    [Fact]
    public async Task Hedging_waits_for_the_primary_model()
    {
        await using var main = new FaultyProvider(FaultyReply.FromFile(Fixture("responses-text-stream.sse")).After(TimeSpan.FromSeconds(1)));

        Assert.NotEmpty(await AskAsync(main, null, 0.1, streaming: true));
    }
}
