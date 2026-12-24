using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Ziarno.Activities;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>
/// Missing provider credentials: by default they stop startup with a message that names the missing setting. With
/// <c>FailOnMissingCredentials = false</c> the models of such a provider are not configured, which shows in the model status, the health
/// check, the live check and failover without an HTTP call. No models are used: the provider without a key points at a local server that
/// counts connections (there must be none), and the fallback Anthropic provider at a local server that drops every connection.
/// </summary>
public sealed class MissingCredentialsTests : IDisposable
{
    private const string MissingKey =
        "Providers:openai: missing ApiKey: set it in user secrets or in the environment variable Ziarno__Providers__openai__ApiKey.";

    private readonly TcpListener _counting = new(IPAddress.Loopback, 0);
    private readonly TcpListener _dropping = new(IPAddress.Loopback, 0);
    private int _connections;

    public MissingCredentialsTests()
    {
        _counting.Start();
        _dropping.Start();
        _ = AcceptAsync(_counting, () => Interlocked.Increment(ref _connections));
        _ = AcceptAsync(_dropping, () => { });
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Url(TcpListener listener) => $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";

    private static async Task AcceptAsync(TcpListener listener, Action accepted)
    {
        while (true)
        {
            try
            {
                using var socket = await listener.AcceptSocketAsync();
                accepted();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// "openai" without a key (its address is the server that counts connections) and a local Anthropic provider with a key on the server
    /// that drops connections. Tasks: one with a fallback, one with only the model without a key, one with two models without a key;
    /// embeddings at the provider without a key.
    /// </summary>
    private void Configure(ZiarnoOptions o, bool failOnMissing)
    {
        o.FailOnMissingCredentials = failOnMissing;
        o.Retry.MaxRetries = 0;
        o.Providers["openai"] = new() { Type = "OpenAI", Endpoint = Url(_counting) };
        o.Providers["lokalny"] = new() { Type = "Anthropic", Endpoint = Url(_dropping), ApiKey = "nieistotny" };
        o.Models["sol"] = new() { Provider = "openai", Model = "gpt-6.1-sol", Reasoning = "low" };
        o.Models["luna"] = new() { Provider = "openai", Model = "gpt-6-luna", Reasoning = "low" };
        o.Models["haiku"] = new() { Provider = "lokalny", Model = "claude-haiku-5-5" };
        o.Tasks["default"] = new() { Model = "sol", Fallback = ["haiku"] };
        o.Tasks["bez-klucza"] = new() { Model = "sol" };
        o.Tasks["oba-bez-klucza"] = new() { Model = "sol", Fallback = ["luna"] };
        o.Embeddings["default"] = new() { Provider = "openai", Model = "text-embedding-3-large", Dimensions = 256 };
    }

    private ServiceProvider Build(bool failOnMissing, ILoggerProvider? logs = null)
    {
        var services = new ServiceCollection();
        if (logs is not null)
        {
            services.AddLogging(b => b.AddProvider(logs));
        }

        services.AddZiarno(o => Configure(o, failOnMissing)).AddOpenAI().AddAnthropic();
        services.AddHealthChecks().AddZiarno().AddZiarno("ziarno-zaleznosci", HealthStatus.Unhealthy);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Missing_key_stops_startup_by_default_with_the_expected_message()
    {
        using var host = Build(failOnMissing: true);

        var error = Assert.Throws<OptionsValidationException>(() => host.GetRequiredService<IZiarno>());
        Assert.Equal([MissingKey], error.Failures);
    }

#pragma warning disable ZIARNO026 // Publiczny potok czatu pod eksperymentalnym rejestrem.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Chat_refuses_a_copy_of_a_closed_scope_before_reaching_the_provider(bool streaming, bool directModel)
    {
        using var host = Build(failOnMissing: false);
        var ai = host.GetRequiredService<IZiarno>();
        var chat = directModel ? ai.ChatModel("sol") : ai.Chat("bez-klucza");
        await using var activity = new TestActivity();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task stale;
        using (activity.Use()) stale = InvokeFromCopiedContextAsync();
        start.SetResult();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => stale);
        Assert.Contains("scope", error.Message, StringComparison.OrdinalIgnoreCase);
        var control = await Assert.ThrowsAsync<LlmException>(InvokeChatAsync);
        Assert.Equal(LlmErrorKind.Unauthorized, control.Kind);
        Assert.Equal(0, _connections);

        async Task InvokeFromCopiedContextAsync()
        {
            await start.Task.WaitAsync(Ct);
            await InvokeChatAsync();
        }

        async Task InvokeChatAsync()
        {
            if (streaming)
            {
                await using var stream = chat.GetStreamingResponseAsync("próba zakresu", cancellationToken: Ct).GetAsyncEnumerator(Ct);
                await stream.MoveNextAsync();
            }
            else
            {
                await chat.GetResponseAsync("próba zakresu", cancellationToken: Ct);
            }
        }
    }

    [Fact]
    public async Task Embeddings_refuse_a_copy_of_a_closed_scope_before_reaching_the_provider()
    {
        await using var host = Build(failOnMissing: false);
        var embeddings = host.GetRequiredService<IZiarno>().Embeddings();
        await using var activity = new TestActivity();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task stale;
        using (activity.Use()) stale = InvokeFromCopiedContextAsync();
        start.SetResult();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => stale);
        Assert.Contains("scope", error.Message, StringComparison.OrdinalIgnoreCase);
        var control = await Assert.ThrowsAsync<LlmException>(() => embeddings.GenerateAsync(["próba"], cancellationToken: Ct));
        Assert.Equal(LlmErrorKind.Unauthorized, control.Kind);
        Assert.Equal(0, _connections);

        async Task InvokeFromCopiedContextAsync()
        {
            await start.Task.WaitAsync(Ct);
            await embeddings.GenerateAsync(["próba zakresu"], cancellationToken: Ct);
        }
    }

    private sealed class TestActivity() : AiActivity(new AiActivityOwner("test-app", "test-person"))
    {
        protected override ValueTask OnCompletedAsync() => ValueTask.CompletedTask;
    }
#pragma warning restore ZIARNO026

    [Fact]
    public void With_false_a_missing_key_does_not_stop_startup_and_the_models_are_not_configured()
    {
        using var logs = new ListLoggerProvider();
        using var host = Build(failOnMissing: false, logs);

        Assert.True(host.GetRequiredService<IOptionsMonitor<ZiarnoOptions>>().Get(Options.DefaultName).Providers.ContainsKey("openai"));
        var statuses = host.GetRequiredService<IZiarno>().ModelStatuses().ToDictionary(s => s.Model);

        foreach (var alias in new[] { "sol", "embeddings:default" })
        {
            var status = statuses[alias];
            Assert.Equal(ModelState.NotConfigured, status.State);
            Assert.Equal(LlmErrorKind.Unauthorized, status.LastErrorKind);
            Assert.StartsWith("missing credentials for provider 'openai': missing ApiKey", status.LastError, StringComparison.Ordinal);
            Assert.Null(status.SkippedUntil);
        }

        Assert.Equal(ModelState.Healthy, statuses["haiku"].State);

        // One startup warning despite several reads of the options, and without the key of the other provider.
        var warnings = logs.Messages.Where(m => m.Level == LogLevel.Warning && m.Text.Contains("has no credentials", StringComparison.Ordinal)).ToList();
        Assert.Single(warnings);
        Assert.Contains("openai", warnings[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("nieistotny", warnings[0].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void With_false_structural_errors_still_stop_startup()
    {
        using var azure = new ServiceCollection()
            .AddZiarno(o =>
            {
                o.FailOnMissingCredentials = false;
                o.Providers["azure"] = new() { Type = "AzureOpenAI" };
                o.Models["sol"] = new() { Provider = "azure", Model = "gpt-6.1-sol-eu" };
                o.Tasks["default"] = new() { Model = "sol" };
            })
            .AddOpenAI().Services.BuildServiceProvider();
        var error = Assert.Throws<OptionsValidationException>(() => azure.GetRequiredService<IZiarno>());
        Assert.Equal(["Providers:azure: missing Endpoint (e.g. https://<resource>.openai.azure.com)."], error.Failures);

        using var unknownModel = new ServiceCollection()
            .AddZiarno(o =>
            {
                Configure(o, failOnMissing: false);
                o.Tasks["literowka"] = new() { Model = "sool" };
            })
            .AddOpenAI().AddAnthropic().Services.BuildServiceProvider();
        error = Assert.Throws<OptionsValidationException>(() => unknownModel.GetRequiredService<IZiarno>());
        Assert.Contains("sool", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ApiKey", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Custom_provider_that_checks_the_key_in_Validate_stays_fail_closed()
    {
        using var host = new ServiceCollection()
            .AddZiarno(o =>
            {
                o.FailOnMissingCredentials = false;
                o.Providers["wlasny"] = new() { Type = "Wlasny" };
                o.Models["m"] = new() { Provider = "wlasny", Model = "m" };
                o.Tasks["default"] = new() { Model = "m" };
            })
            .AddProvider<OldStyleProvider>().Services.BuildServiceProvider();

        var error = Assert.Throws<OptionsValidationException>(() => host.GetRequiredService<IZiarno>());
        Assert.Equal(["Providers:wlasny: missing ApiKey."], error.Failures);
    }

    [Fact]
    public void Google_without_an_ADC_file_stops_startup_by_default_and_with_false_the_model_is_not_configured()
    {
        var missing = Path.Combine(Path.GetTempPath(), "ziarno-brak-adc-" + Guid.NewGuid().ToString("N") + ".json");
        ServiceProvider Vertex(bool failOnMissing) => new ServiceCollection()
            .AddZiarno(o =>
            {
                o.FailOnMissingCredentials = failOnMissing;
                o.Providers["vertex"] = new() { Type = "Vertex", Settings = { ["CredentialsPath"] = missing } };
                o.Models["flash36"] = new() { Provider = "vertex", Model = "gemini-3.6-flash", Reasoning = "none" };
                o.Tasks["default"] = new() { Model = "flash36" };
            })
            .AddGoogle().Services.BuildServiceProvider();

        using (var strict = Vertex(failOnMissing: true))
        {
            var error = Assert.Throws<OptionsValidationException>(() => strict.GetRequiredService<IZiarno>());
            Assert.Equal([$"Providers:vertex: Google credentials file not found ({missing}) — set Settings:CredentialsPath or GOOGLE_APPLICATION_CREDENTIALS."],
                error.Failures);
        }

        using var lenient = Vertex(failOnMissing: false);
        var status = Assert.Single(lenient.GetRequiredService<IZiarno>().ModelStatuses());
        Assert.Equal(ModelState.NotConfigured, status.State);
        Assert.Contains("Google credentials file not found", status.LastError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Without_another_model_the_call_ends_immediately_without_HTTP(bool streaming)
    {
        await using var host = Build(failOnMissing: false);
        var ai = host.GetRequiredService<IZiarno>();

        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            if (streaming)
            {
                await foreach (var _ in ai.Chat("bez-klucza").GetStreamingResponseAsync("Odpowiedz: OK.", cancellationToken: Ct))
                {
                }
            }
            else
            {
                await ai.ChatModel("sol").GetResponseAsync("Odpowiedz: OK.", cancellationToken: Ct);
            }
        });
        Assert.Equal(LlmErrorKind.Unauthorized, error.Kind);
        Assert.Equal("openai", error.Provider);
        Assert.StartsWith("missing credentials for provider 'openai'", error.Message, StringComparison.Ordinal);

        // The fallback has no key either: the error is that of the primary model, without going through the next ones.
        var both = await Assert.ThrowsAsync<LlmException>(() => ai.Chat("oba-bez-klucza").GetResponseAsync("Odpowiedz: OK.", cancellationToken: Ct));
        Assert.Equal("gpt-6.1-sol", both.ProviderModel);

        var embeddings = await Assert.ThrowsAsync<LlmException>(() => ai.Embeddings().GenerateAsync(["test"], cancellationToken: Ct));
        Assert.Equal(LlmErrorKind.Unauthorized, embeddings.Kind);

        // The status does not change (neither "failing" nor "skipped"), and there is no connection to the provider without a key.
        Assert.All(ai.ModelStatuses().Where(s => s.Model is "sol" or "embeddings:default"), s => Assert.Equal(ModelState.NotConfigured, s.State));
        Assert.Equal(0, Volatile.Read(ref _connections));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failover_skips_the_model_without_a_key_and_returns_the_error_of_the_fallback(bool streaming)
    {
        await using var host = Build(failOnMissing: false);
        var ai = host.GetRequiredService<IZiarno>();

        // The fallback (Anthropic on the server that drops connections) fails; the error must be its own, not the missing credentials of the primary.
        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            if (streaming)
            {
                await foreach (var _ in ai.Chat().GetStreamingResponseAsync("Odpowiedz: OK.", cancellationToken: Ct))
                {
                }
            }
            else
            {
                await ai.Chat().GetResponseAsync("Odpowiedz: OK.", cancellationToken: Ct);
            }
        });
        Assert.Equal(LlmErrorKind.Unavailable, error.Kind);
        Assert.Equal("lokalny", error.Provider);

        var statuses = ai.ModelStatuses().ToDictionary(s => s.Model);
        Assert.Equal(ModelState.NotConfigured, statuses["sol"].State);
        Assert.Equal(ModelState.Failing, statuses["haiku"].State);
        Assert.Equal(0, Volatile.Read(ref _connections));
    }

    [Fact]
    public async Task Health_check_is_degraded_and_a_task_with_only_an_unconfigured_model_is_reported_without_a_model()
    {
        await using var host = Build(failOnMissing: false);
        var report = await host.GetRequiredService<HealthCheckService>().CheckHealthAsync(Ct);

        var entry = report.Entries["ziarno"];
        Assert.Equal(HealthStatus.Degraded, entry.Status);
        Assert.Equal("not configured (missing provider credentials)", entry.Data["sol"]);
        Assert.Equal("not configured (missing provider credentials)", entry.Data["embeddings:default"]);
        Assert.Equal("bez-klucza, oba-bez-klucza", entry.Data["tasks without a model"]); // "default" has a working fallback
        Assert.Equal(HealthStatus.Unhealthy, report.Entries["ziarno-zaleznosci"].Status);
    }

    [Fact]
    public async Task Live_check_reports_missing_credentials_without_a_call()
    {
        await using var host = Build(failOnMissing: false);
        var checks = await host.GetRequiredService<IZiarno>().CheckAsync(["bez-klucza"], cancellationToken: Ct);

        var model = Assert.Single(checks, c => c.Kind == "model"); // only from the routes of the checked tasks, without "luna"
        Assert.Equal("sol", model.Name);
        Assert.False(model.Ok);
        Assert.StartsWith("missing credentials for provider 'openai': missing ApiKey", model.Error, StringComparison.Ordinal);

        var task = Assert.Single(checks, c => c.Kind == "task");
        Assert.False(task.Ok);
        Assert.StartsWith("Unauthorized: missing credentials for provider 'openai'", task.Error, StringComparison.Ordinal);

        var embeddings = Assert.Single(checks, c => c.Kind == "embeddings");
        Assert.False(embeddings.Ok);
        Assert.StartsWith("missing credentials for provider 'openai'", embeddings.Error, StringComparison.Ordinal);
        Assert.Equal(0, Volatile.Read(ref _connections));
    }

    public void Dispose()
    {
        _counting.Stop();
        _dropping.Stop();
    }

    /// <summary>A provider that checks the key in <see cref="IZiarnoProvider.Validate"/>; it must stay fail closed.</summary>
    private sealed class OldStyleProvider : IZiarnoProvider
    {
        public IReadOnlyCollection<string> Types { get; } = ["Wlasny"];

        public IEnumerable<string> Validate(string name, ProviderOptions options) =>
            string.IsNullOrEmpty(options.ApiKey) ? ["missing ApiKey."] : [];

        public IChatClient CreateChatClient(ProviderContext context) => throw new NotSupportedException();
    }

    private sealed class ListLoggerProvider : ILoggerProvider
    {
        public List<(LogLevel Level, string Text)> Messages { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose()
        {
        }

        private sealed class Logger(ListLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner.Messages)
                {
                    owner.Messages.Add((logLevel, formatter(state, exception)));
                }
            }
        }
    }
}
