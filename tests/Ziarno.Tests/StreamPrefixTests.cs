using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Google;
using Ziarno.Ollama;
using Ziarno.OpenAI;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Every recorded stream cut after each event and ended normally, as by an intermediate server that closed the response without a network
/// error. A cut response must be an error. Without an error only the same result as the whole recording may be returned: the text, the calls
/// and the finish reason.
/// </summary>
public sealed class StreamPrefixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("Anthropic", "claude-haiku-5-5", "anthropic-thinking-tool.sse")]
    [InlineData("Anthropic", "claude-haiku-5-5", "anthropic-thinking-dropped.sse")]
    [InlineData("Anthropic", "claude-haiku-5-5", "anthropic-web-search-stream.sse")]
    [InlineData("OpenAI", "gpt-6.1-sol", "responses-text-stream.sse")]
    [InlineData("OpenAI", "gpt-6.1-sol", "responses-reasoning-function-call.sse")]
    [InlineData("OpenAI", "gpt-6.1-sol", "responses-parallel-function-calls.sse")]
    [InlineData("OpenAI", "gpt-6.1-sol", "responses-commentary-json.sse")]
    [InlineData("GeminiApi", "gemini-3.8-flash", "gemini-function-call.sse")]
    [InlineData("GeminiApi", "gemini-3.8-flash", "gemini-text-after-tools.sse")]
    [InlineData("GeminiApi", "gemini-3.8-flash", "gemini-api/function-call.sse")]
    [InlineData("OpenAICompatible", "model", "chat-completions/ollama-v1-text.sse")]
    [InlineData("OpenAICompatible", "model", "chat-completions/ollama-v1-tool-call.sse")]
    [InlineData("OpenAICompatible", "model", "chat-completions/openrouter-gemini-tool-call.sse")]
    [InlineData("OpenAICompatible", "model", "chat-completions/openrouter-haiku-thinking-tool.sse")]
    [InlineData("OpenAICompatible", "model", "chat-completions/openrouter-oss-reasoning.sse")]
    [InlineData("Ollama", "gemma4:26b", "ollama-stream.ndjson")]
    public async Task Stream_cut_at_any_point_does_not_pass_for_a_complete_response(string type, string model, string fixture)
    {
        var path = Path.Combine([AppContext.BaseDirectory, "Fixtures", .. fixture.Split('/')]);
        var recorded = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
        var events = recorded.Split(path.EndsWith(".sse", StringComparison.Ordinal) ? "\n\n" : "\n", StringSplitOptions.RemoveEmptyEntries).Length;
        var (full, error) = await RunAsync(type, model, FaultyReply.FromFile(path));
        Assert.Null(error);
        Assert.NotNull(full);

        var silent = new List<string>();
        for (var n = 0; n < events; n++)
        {
            var (cut, failure) = await RunAsync(type, model, FaultyReply.FromFile(path, breakAfter: n, then: StreamEnd.End));
            if (failure is null && cut != full)
            {
                silent.Add($"{n}/{events}: {cut}");
            }
            else if (failure is not null and not LlmException)
            {
                silent.Add($"{n}/{events}: {failure.GetType().Name} {failure.Message}");
            }
        }

        Assert.True(silent.Count == 0, $"whole: {full}\n{string.Join('\n', silent)}");
    }

    private static async Task<(string? Result, Exception? Error)> RunAsync(string type, string model, FaultyReply reply)
    {
        await using var server = new FaultyProvider(reply);
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["p"] = new()
            {
                Type = type,
                Endpoint = type == GoogleProvider.GeminiApiType ? server.Url + "v1beta" : server.Url.TrimEnd('/'),
                ApiKey = "offline-fixture",
                TimeoutSeconds = 10,
            };
            o.Models["m"] = new() { Provider = "p", Model = model };
            o.Tasks["chat"] = new() { Model = "m", EmptyTurnNudge = "" };
        }).AddOpenAI().AddGoogle().AddAnthropic().AddOllama();
        await using var host = services.BuildServiceProvider();
        try
        {
            var response = await host.GetRequiredService<IZiarno>().Chat("chat").GetStreamingResponseAsync("Question.", null, Ct).ToChatResponseAsync(Ct);
            var calls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()
                .Select(c => c.Name + "(" + string.Join(",", c.Arguments?.Select(a => a.Key + "=" + a.Value) ?? []) + ")");
            return ($"[{response.FinishReason}] {response.Text} {string.Join(' ', calls)}", null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !Ct.IsCancellationRequested)
        {
            return (null, ex);
        }
    }
}
