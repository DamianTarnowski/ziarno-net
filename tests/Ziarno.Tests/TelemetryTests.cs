using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.OpenAI;
using Ziarno.Pipeline;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// OpenTelemetry traces of embeddings on real clients and a local server that breaks the
/// connection, without models. The listener is global, so traces are selected by a model name unique to the test.
/// </summary>
public sealed class TelemetryTests : IDisposable
{
    private readonly ConcurrentQueue<Activity> _activities = new();
    private readonly ActivityListener _listener;
    private readonly TcpListener _server = new(IPAddress.Loopback, 0);

    public TelemetryTests()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == ZiarnoTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = _activities.Enqueue,
        };
        ActivitySource.AddActivityListener(_listener);
        _server.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    using var socket = await _server.AcceptSocketAsync();
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                    return;
                }
            }
        });
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Uri Endpoint => new($"http://127.0.0.1:{((IPEndPoint)_server.LocalEndpoint).Port}");

    [Fact]
    public async Task Embeddings_have_a_trace_like_chat()
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["lokalny"] = new() { Type = "OpenAI", Endpoint = Endpoint.ToString(), ApiKey = "klucz" };
            o.Embeddings["default"] = new() { Provider = "lokalny", Model = "model-sladu-embeddingow" };
            o.Retry.MaxRetries = 0;
        }).AddOpenAI();
        await using var host = services.BuildServiceProvider();

        await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(["Poufne: tekst"], cancellationToken: Ct));

        var activity = Assert.Single(_activities, a => a.DisplayName.Contains("model-sladu-embeddingow", StringComparison.Ordinal));
        Assert.StartsWith("embeddings", activity.DisplayName, StringComparison.Ordinal);
    }

    /// <summary>
    /// OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT=true puts messages into the traces of ordinary tasks, but never of a sensitive one.
    /// The variable is read once per process, so run this test also with the variable set.
    /// </summary>
    [Fact]
    public async Task Traces_of_a_sensitive_task_never_contain_messages()
    {
        var captured = string.Equals(Environment.GetEnvironmentVariable("OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT"), "true", StringComparison.OrdinalIgnoreCase);
        await using var server = new FaultyProvider(FaultyReply.FromFile(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ollama-tool-call.json")));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["local"] = new() { Type = "Ollama", Endpoint = server.Url };
            o.Models["trace-ordinary"] = new() { Provider = "local", Model = "trace-ordinary", Local = true };
            o.Models["trace-sensitive"] = new() { Provider = "local", Model = "trace-sensitive", Local = true };
            o.Tasks["ordinary"] = new() { Model = "trace-ordinary" };
            o.Tasks["sensitive"] = new() { Model = "trace-sensitive", Sensitive = true };
        }).AddOllama();
        await using var host = services.BuildServiceProvider();
        var ai = host.GetRequiredService<IZiarno>();

        await ai.Chat("ordinary").GetResponseAsync("the secret word is barley", cancellationToken: Ct);
        await ai.Chat("sensitive").GetResponseAsync("the secret word is barley", cancellationToken: Ct);

        Assert.Equal(captured, Contains("trace-ordinary"));
        Assert.False(Contains("trace-sensitive"));

        bool Contains(string model)
        {
            var traces = _activities.Where(a => a.DisplayName.Contains(model, StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(traces);
            return traces.Any(a => a.TagObjects.Any(t => t.Value?.ToString()?.Contains("barley", StringComparison.Ordinal) == true)
                || a.Events.Any(e => e.Tags.Any(t => t.Value?.ToString()?.Contains("barley", StringComparison.Ordinal) == true)));
        }
    }

    public void Dispose()
    {
        _listener.Dispose();
        _server.Stop();
    }
}
