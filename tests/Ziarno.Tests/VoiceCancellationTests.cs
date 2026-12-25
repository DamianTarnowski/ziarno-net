using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Google;
using Ziarno.OpenAI;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// The app cancels reading at the very moment a message arrives. That breaks the socket after the message was received, so only the next
/// receive finds a broken connection. It is still the app's cancellation, not a failure of the provider.
/// </summary>
public sealed class VoiceCancellationTests
{
    [Theory, InlineData(false), InlineData(true)]
    public async Task Reading_cancelled_on_an_already_broken_socket_is_a_cancellation(bool gemini)
    {
        var ct = TestContext.Current.CancellationToken;
        var recording = Path.Combine(AppContext.BaseDirectory, "Fixtures", gemini ? "gemini-live-tool-call.jsonl" : "realtime-tool-call.jsonl");
        await using var server = new FaultyProvider(FaultyReply.WebSocket([.. File.ReadLines(recording).Where(l => l.Length > 0)], afterClientMessages: gemini ? 1 : 0));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddZiarno(o =>
        {
            o.Providers["p"] = gemini
                ? new() { Type = "GeminiApi", ApiKey = "klucz", Settings = { ["LiveEndpoint"] = server.WebSocketUrl, ["Resumption"] = "false" } }
                : new() { Type = "OpenAI", ApiKey = "klucz", Endpoint = server.Url };
            o.Models["rt"] = new() { Provider = "p", Model = gemini ? "gemini-3.8-live" : "gpt-realtime-2.1" };
            o.Realtime.Tasks["glos"] = new() { Model = "rt" };
        }).AddGoogle().AddOpenAI();
        await using var host = services.BuildServiceProvider();
        await using var session = await host.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in session.GetStreamingResponseAsync(stop.Token))
            {
                if (!stop.IsCancellationRequested)
                {
                    session.GetService<GeminiLiveSession>()?.DropConnectionForTest();
                    session.GetService<OpenAIRealtimeSession>()?.DropConnectionForTest();
                    await stop.CancelAsync();
                }
            }
        });
    }
}
