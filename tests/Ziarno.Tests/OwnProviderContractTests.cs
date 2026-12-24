using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Budgets;
using Ziarno.Google;
using Ziarno.Providers;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>
/// What a provider written outside Ziarno can rely on: ordinary .NET exceptions count as errors of the model, the time limit holds, and an answer
/// without usage still has a cost. The provider is a stub, because the subject is the pipeline around it.
/// </summary>
public sealed class OwnProviderContractTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class OwnProvider : IZiarnoProvider
    {
        public Func<CancellationToken, Task<ChatResponse>> Main { get; set; } = null!;

        public IReadOnlyCollection<string> Types { get; } = ["Own"];

        public IChatClient CreateChatClient(ProviderContext context) =>
            new Client(context.Name == "main" ? ct => Main(ct) : static _ => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "from the spare"))));

        private sealed class Client(Func<CancellationToken, Task<ChatResponse>> respond) : IChatClient
        {
            public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
                respond(cancellationToken);

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                foreach (var update in (await respond(cancellationToken).ConfigureAwait(false)).ToChatResponseUpdates())
                {
                    yield return update;
                }
            }

            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public void Dispose()
            {
            }
        }
    }

    private static (ServiceProvider Host, IZiarno Ai) Host(Func<CancellationToken, Task<ChatResponse>> main, int? timeout = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IZiarnoProvider>(new OwnProvider { Main = main });
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["main"] = new() { Type = "Own", TimeoutSeconds = timeout };
            o.Providers["spare"] = new() { Type = "Own" };
            o.Models["a"] = new() { Provider = "main", Model = "model-a", Pricing = new() { InputPerMillion = 1m, OutputPerMillion = 5m } };
            o.Models["b"] = new() { Provider = "spare", Model = "model-b", Pricing = new() { InputPerMillion = 1m, OutputPerMillion = 5m } };
            o.Tasks["default"] = new() { Model = "a", Fallback = ["b"] };
        });
        var host = services.BuildServiceProvider();
        return (host, host.GetRequiredService<IZiarno>());
    }

    [Theory]
    [InlineData("http", LlmErrorKind.Unavailable, false)]
    [InlineData("http", LlmErrorKind.Unavailable, true)]
    [InlineData("status", LlmErrorKind.RateLimited, false)]
    [InlineData("json", LlmErrorKind.ServerError, false)]
    [InlineData("json", LlmErrorKind.ServerError, true)]
    [InlineData("timeout", LlmErrorKind.Timeout, false)]
    public async Task Ordinary_exception_gets_a_kind_and_goes_to_the_fallback_model(string what, LlmErrorKind kind, bool streaming)
    {
        var (host, ai) = Host(_ => throw (what switch
        {
            "http" => new HttpRequestException("connection refused"),
            "status" => new HttpRequestException("too many", null, HttpStatusCode.TooManyRequests),
            "json" => new JsonException("not JSON"),
            _ => (Exception)new TaskCanceledException("HttpClient.Timeout"),
        }));
        using var owned = host;
        using var usage = UsageScope.Begin();

        var response = streaming
            ? await ai.Chat("default").GetStreamingResponseAsync("Hi", cancellationToken: Ct).ToChatResponseAsync(Ct)
            : await ai.Chat("default").GetResponseAsync("Hi", cancellationToken: Ct);

        Assert.Equal("from the spare", response.Text);
        Assert.Equal(kind, ai.ModelStatuses().Single(s => s.Model == "a").LastErrorKind);
        // Nothing is charged for a refused call; a call without an answer in time may be, so its input is estimated.
        Assert.Equal(kind == LlmErrorKind.Timeout ? ["a", "b"] : ["b"], usage.Records.Select(r => r.Model));
    }

    /// <summary>A client that never looks at the limit still loses the call to the fallback model.</summary>
    [Fact]
    public async Task Time_limit_of_the_provider_holds_without_help_from_the_client()
    {
        var (host, ai) = Host(async ct =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return null!;
        }, timeout: 1);
        using var owned = host;

        Assert.Equal("from the spare", (await ai.Chat("default").GetResponseAsync("Hi", cancellationToken: Ct)).Text);
    }

    [Fact]
    public async Task Answer_without_usage_costs_the_estimate_and_a_programming_error_is_not_hidden()
    {
        var (host, ai) = Host(_ => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, new string('x', 4_000)))));
        using (host)
        {
            var response = await ai.Chat("default").GetResponseAsync(new string('y', 4_000), cancellationToken: Ct);
            Assert.InRange(response.GetCost()!.Value, 0.000_5m, 0.05m);
        }

        var (broken, other) = Host(_ => throw new InvalidOperationException("a bug of the provider"));
        using (broken)
        {
            Assert.Equal("a bug of the provider", (await Assert.ThrowsAsync<InvalidOperationException>(() => other.Chat("default").GetResponseAsync("Hi", cancellationToken: Ct))).Message);
        }
    }

    private sealed class Http(Func<Task<HttpResponseMessage>> respond) : HttpMessageHandler, IHttpClientFactory
    {
        public int Requests;

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            return respond();
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>The token server fails: parallel calls share one request and its error, and a token that still works is used until it expires.</summary>
    [Fact]
    public async Task Google_token_is_fetched_once_for_everybody_and_survives_a_failed_refresh()
    {
        var file = Path.Combine(Path.GetTempPath(), $"ziarno-adc-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(file, """{"type":"authorized_user","client_id":"id","client_secret":"offline-fixture","refresh_token":"offline-fixture"}""", Ct);
        try
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fail = true;
            using var http = new Http(async () =>
            {
                await gate.Task;
                return fail
                    ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"access_token":"token-1","expires_in":3600}""") };
            });
            var clock = new Clock();
            var tokens = new GoogleAccessTokens(http, clock);

            var calls = Enumerable.Range(0, 20).Select(_ => Assert.ThrowsAsync<LlmException>(() => tokens.GetTokenAsync(file, Ct))).ToList();
            await Task.Delay(50, Ct);
            gate.SetResult();
            var errors = await Task.WhenAll(calls);
            Assert.All(errors, error => Assert.True(error.IsTransient));
            Assert.Equal(20, errors.Distinct().Count());   // the pipeline writes to the exception, so each caller has its own
            Assert.Equal(1, http.Requests);

            fail = false;
            Assert.Equal("token-1", await tokens.GetTokenAsync(file, Ct));
            fail = true;
            clock.Now += TimeSpan.FromMinutes(57);   // time to refresh, but the token is valid for three more minutes
            Assert.Equal("token-1", await tokens.GetTokenAsync(file, Ct));
            var asked = http.Requests;
            Assert.Equal("token-1", await tokens.GetTokenAsync(file, Ct));
            Assert.Equal(asked, http.Requests);   // the next attempt comes after a pause
            clock.Now += TimeSpan.FromMinutes(4);
            await Assert.ThrowsAsync<LlmException>(() => tokens.GetTokenAsync(file, Ct));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("https://proxy.example/v1beta", false)]
    public void Voice_through_a_proxy_of_the_Gemini_API_needs_its_own_address(string? endpoint, bool allowed)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["gemini"] = new() { Type = "GeminiApi", ApiKey = "offline-fixture", Endpoint = endpoint };
            o.Models["live"] = new() { Provider = "gemini", Model = "gemini-3.1-flash-live-preview" };
            o.Realtime.Tasks["voice"] = new() { Model = "live" };
        }).AddGoogle();
        using var host = services.BuildServiceProvider();

        if (allowed)
        {
            Assert.NotNull(host.GetRequiredService<IZiarno>().Realtime("voice"));
        }
        else
        {
            Assert.Contains("LiveEndpoint", Assert.ThrowsAny<Exception>(() => host.GetRequiredService<IZiarno>().Realtime("voice")).ToString(), StringComparison.Ordinal);
        }
    }
}
