using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Google;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// A tool call cut off by the output limit in Ollama and Gemini. Ollama closes the JSON of the unfinished arguments, so the call looks
/// complete: in the recording from November 2026 (<c>gemma4:26b</c>, <c>num_predict</c> 12) the customer number C-1042 became <c>"C-"</c>.
/// </summary>
public sealed class TruncatedToolCallTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Theory, InlineData(false), InlineData(true)]
    public async Task Ollama_call_cut_off_by_the_limit_does_not_run(bool streaming)
    {
        await using var server = new FaultyProvider(streaming
            ? FaultyReply.Stream(Fixture("ollama-truncated-tool-call.ndjson"), "application/x-ndjson")
            : FaultyReply.Body(Fixture("ollama-truncated-tool-call.json")));
        var services = new ServiceCollection();
        services.AddZiarno(options =>
        {
            options.Retry.MaxRetries = 0;
            options.Providers["local"] = new() { Type = "Ollama", Endpoint = server.Url };
            options.Models["gemma"] = new() { Provider = "local", Model = "gemma4:26b", Local = true };
            options.Tasks["tickets"] = new() { Model = "gemma" };
        }).AddOllama();
        await using var provider = services.BuildServiceProvider();
        var chat = provider.GetRequiredService<IZiarno>().Chat("tickets");
        var runs = 0;
        var options = new ChatOptions
        {
            Tools = [AIFunctionFactory.Create((string? reason = null, string? customer = null) => { runs++; return "closed"; }, "close_tickets", "Closes tickets.")],
        };
        List<AIContent> seen = [];

        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            if (!streaming)
            {
                await chat.GetResponseAsync("Close the tickets of customer C-1042.", options, Ct);
                return;
            }

            await foreach (var update in chat.GetStreamingResponseAsync("Close the tickets of customer C-1042.", options, Ct))
            {
                seen.AddRange(update.Contents);
            }
        });

        Assert.Equal(LlmErrorKind.OutputTruncated, error.Kind);
        Assert.Equal(0, runs);
        Assert.Empty(seen.OfType<FunctionCallContent>());
    }

    [Fact]
    public void Gemini_call_with_the_output_limit_is_an_error()
    {
        var recorded = Fixture("gemini-function-call.json");
        var cut = recorded.Replace("\"STOP\"", "\"MAX_TOKENS\"", StringComparison.Ordinal);
        Assert.NotEqual(recorded, cut);
        using var document = JsonDocument.Parse(cut);

        var error = Assert.Throws<LlmException>(() => GeminiParser.Parse(document.RootElement, "vertex", "gemini-3.6-flash"));

        Assert.Equal(LlmErrorKind.OutputTruncated, error.Kind);
    }
}
