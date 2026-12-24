using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Ziarno.Google;

namespace Ziarno.Tests;

/// <summary>The explicit Gemini context cache is an optional step: when it cannot be created, the request goes without it.</summary>
public sealed class GeminiContextCacheFailureTests
{
    [Fact]
    public async Task Failure_to_create_the_cache_pauses_further_attempts_and_leaves_a_warning()
    {
        using var http = new FailingHttp();
        var log = new ListLogger();
        var settings = new VertexSettings("gemini", "", "global", "", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1),
            CacheInstructionsAboveChars: 100, ApiKey: "test-key", ApiBase: new Uri("http://127.0.0.1:1/v1beta/"));
        var cache = new GeminiContextCache(settings, new GoogleAccessTokens(http), http, log);

        for (var i = 0; i < 3; i++)
        {
            var body = GeminiRequest.Build([new ChatMessage(ChatRole.User, "Question")],
                new ChatOptions { ModelId = "gemini-3.8-flash", Instructions = new string('I', 500) }, "gemini");
            Assert.Null(await cache.ApplyAsync("gemini-3.8-flash", body, TestContext.Current.CancellationToken));
            Assert.NotNull(body["systemInstruction"]);   // without the cache the instructions go in the request
        }

        Assert.Equal(1, http.Calls);
        Assert.Contains("context cache", Assert.Single(log.Warnings), StringComparison.Ordinal);
    }

    /// <summary>The connection drops before a response arrives.</summary>
    private sealed class FailingHttp : HttpMessageHandler, IHttpClientFactory
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            throw new HttpRequestException("Connection dropped.", null, HttpStatusCode.BadGateway);
        }
    }

    private sealed class ListLogger : ILogger
    {
        private readonly ConcurrentQueue<string> _warnings = new();

        public IReadOnlyCollection<string> Warnings => _warnings;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                _warnings.Enqueue(formatter(state, exception));
            }
        }
    }
}
