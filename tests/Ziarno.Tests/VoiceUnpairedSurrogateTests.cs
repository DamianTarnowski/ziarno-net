using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Google;
using Ziarno.OpenAI;
using Ziarno.Providers;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// An unpaired surrogate (a cut-off emoji, <c>\ud83d</c> without its pair) in a voice conversation, from the provider and in a tool result.
/// It is repaired as in chat, here on the OpenAI Realtime and Gemini Live sockets. The events come from recordings of real sessions;
/// the test inserts the surrogate.
/// </summary>
public sealed class VoiceUnpairedSurrogateTests
{
    private const string Half = "\\ud83d";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static List<string> Recording(string name, params (string Recorded, string Broken)[] changes)
    {
        var lines = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", name)).Where(line => line.Length > 0).ToList();
        foreach (var (recorded, broken) in changes)
        {
            Assert.Contains(lines, line => line.Contains(recorded, StringComparison.Ordinal));
            lines = [.. lines.Select(line => line.Replace(recorded, broken, StringComparison.Ordinal))];
        }

        return lines;
    }

    private static ServiceProvider Host(FaultyProvider server, bool gemini)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var builder = services.AddZiarno(o =>
        {
            o.Providers["p"] = gemini
                ? new() { Type = "GeminiApi", ApiKey = "klucz", Settings = { ["LiveEndpoint"] = server.WebSocketUrl } }
                : new() { Type = "OpenAI", ApiKey = "klucz", Endpoint = server.Url };
            o.Models["rt"] = new() { Provider = "p", Model = gemini ? "gemini-3.8-live" : "gpt-realtime-2.1" };
            o.Realtime.Tasks["glos"] = new() { Model = "rt" };
        });
        _ = gemini ? builder.AddGoogle() : builder.AddOpenAI();
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Runs the conversation until the tool result reaches the provider and, with <paramref name="hear"/>, also a transcription with that
    /// character. The provider is checked alongside reading the conversation: it is silent after the recording, so a result sent after the
    /// last message would wake nobody up.
    /// </summary>
    private static async Task<(string? City, string Heard)> TalkAsync(FaultyProvider server, bool gemini, object result, char? hear = null)
    {
        await using var host = Host(server, gemini);
        string? city = null;
        var tool = AIFunctionFactory.Create((string miasto) =>
        {
            city = miasto;
            return result;
        }, "pogoda", "Pogoda w mieście.");
        await using var session = await host.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(new RealtimeSessionOptions { Tools = [tool] }, Ct);
        var heard = "";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        using var enough = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var reading = ReadAsync();
        while (!reading.IsCompleted && !(server.Requests.SelectMany(r => r.Messages).Any(m => m.Contains("17 stopni", StringComparison.Ordinal))
            && (hear is null || Volatile.Read(ref heard).Contains(hear.Value))))
        {
            await Task.Delay(20, limit.Token);
        }

        await enough.CancelAsync();
        await reading;
        return (city, heard);

        async Task ReadAsync()
        {
            try
            {
                await foreach (var message in session.GetStreamingResponseAsync(enough.Token))
                {
                    if (message is InputAudioTranscriptionRealtimeServerMessage { Transcription: { } text })
                    {
                        Volatile.Write(ref heard, heard + text);
                    }
                }
            }
            catch (OperationCanceledException) when (enough.IsCancellationRequested && !limit.IsCancellationRequested)
            {
                // End of the test.
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unpaired_surrogate_from_the_provider_does_not_break_the_conversation(bool gemini)
    {
        var lines = gemini
            ? Recording("gemini-live-tool-call.jsonl", ("\"miasto\":\"Kraków\"", $"\"miasto\":\"Kraków{Half}\""), ("pogoda w Krakowie?", $"pogoda w Krakowie?{Half}"))
            : Recording("realtime-tool-call.jsonl", ("\\\"miasto\\\":\\\"Kraków\\\"", $"\\\"miasto\\\":\\\"Kraków\\{Half}\\\""), ("\"delta\":\"J\"", $"\"delta\":\"J{Half}\""));
        await using var server = new FaultyProvider(FaultyReply.WebSocket(lines, afterClientMessages: gemini ? 1 : 0));

        var (city, heard) = await TalkAsync(server, gemini, "17 stopni", hear: '\uFFFD');

        Assert.Equal("Kraków\uFFFD", city);
        Assert.Contains('\uFFFD', heard);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Unpaired_surrogate_in_a_tool_result_does_not_break_the_conversation(bool gemini, bool json)
    {
        var lines = Recording(gemini ? "gemini-live-tool-call.jsonl" : "realtime-tool-call.jsonl");
        await using var server = new FaultyProvider(FaultyReply.WebSocket(lines, afterClientMessages: gemini ? 1 : 0));
        const string Text = "17 stopni \ud83d";
        object result = json ? new System.Text.Json.Nodes.JsonObject { ["opis"] = Text, ["z\ud83d"] = 1 } : Text;

        await TalkAsync(server, gemini, result);

        var sent = Assert.Single(server.Requests.SelectMany(r => r.Messages), m => m.Contains("17 stopni", StringComparison.Ordinal));
        Assert.Contains("fffd", sent, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(sent, ZiarnoJson.ReplaceUnpairedSurrogates(sent));
    }
}
