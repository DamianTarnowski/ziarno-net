using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Ziarno.Google;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>Validation and passing of credentials; no model responses and no network calls.</summary>
public sealed class GoogleTokenSourceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProviderOptions Options(string? source = "Application")
    {
        var options = new ProviderOptions
        {
            Type = "Vertex",
            Settings =
            {
                ["ProjectId"] = "project-from-application",
                ["CredentialsPath"] = Path.Combine(Path.GetTempPath(), "ziarno-missing-credentials", "adc.json"),
            },
        };
        if (source is not null) options.Settings["TokenSource"] = source;
        return options;
    }

    private static VertexSettings Settings(string provider, bool application = true) => new(
        provider, "project-" + provider, "global", Options().Settings["CredentialsPath"],
        TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), UseApplicationTokens: application);

    private sealed class Source(Func<string, CancellationToken, ValueTask<string>> read) : IGoogleAccessTokenSource
    {
        public List<string> Providers { get; } = [];

        public ValueTask<string> GetAccessTokenAsync(string providerName, CancellationToken cancellationToken)
        {
            Providers.Add(providerName);
            return read(providerName, cancellationToken);
        }
    }

    private static ServiceProvider Host(Source? source = null, Action<ZiarnoOptions>? configure = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient();
        services.AddZiarno(options => configure?.Invoke(options)).AddGoogle();
        if (source is not null) services.AddSingleton<IGoogleAccessTokenSource>(source);
        configureServices?.Invoke(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    private static GoogleProvider Provider(ServiceProvider host) => Assert.IsType<GoogleProvider>(
        Assert.Single(host.GetServices<IZiarnoProvider>()));

    [Fact]
    public void Application_source_validates_without_a_file_or_token_fetch()
    {
        var source = new Source((_, _) => throw new InvalidOperationException("Validation must not query the token source."));
        using var host = Host(source);
        var provider = Provider(host);

        Assert.Empty(provider.ValidateCredentials("vertex", Options()));
        Assert.Empty(provider.Validate("vertex", Options()));
        Assert.Empty(source.Providers);
    }

    [Fact]
    public void Missing_source_is_a_credential_failure_and_missing_project_is_a_configuration_error()
    {
        using var host = Host();
        Assert.Contains("IGoogleAccessTokenSource", Assert.Single(Provider(host).ValidateCredentials("vertex", Options())));

        var options = Options();
        options.Settings.Remove("ProjectId");
        Assert.Contains("ProjectId", Assert.Single(Provider(host).Validate("vertex", options)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("File")]
    [InlineData("file")]
    public void File_mode_still_requires_ADC_when_an_application_source_is_registered(string? mode)
    {
        var source = new Source((_, _) => throw new InvalidOperationException("The application source is not selected."));
        using var host = Host(source);

        Assert.Contains("Google credentials file not found", Assert.Single(Provider(host).ValidateCredentials("vertex", Options(mode))));
        Assert.Empty(source.Providers);
    }

    [Theory]
    [InlineData("Auto")]
    [InlineData(" Application ")]
    [InlineData(" ")]
    [InlineData("\t")]
    [InlineData("\n")]
    public void Unknown_source_never_switches_authentication(string source)
    {
        using var host = Host();
        var provider = Provider(host);
        Assert.Contains("File or Application", Assert.Single(provider.Validate("vertex", Options(source))));
        Assert.Empty(provider.ValidateCredentials("vertex", Options(source)));
        var error = Assert.Throws<LlmException>(() => provider.CreateChatClient(new ProviderContext("vertex", Options(source), host)));
        Assert.Equal(LlmErrorKind.InvalidRequest, error.Kind);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Unknown_source_blocks_the_catalog_even_when_missing_credentials_are_tolerated(bool failOnMissing)
    {
        using var host = Host(configure: options =>
        {
            options.FailOnMissingCredentials = failOnMissing;
            options.Providers["vertex"] = Options("Auto");
            options.Models["flash"] = new() { Provider = "vertex", Model = "gemini-3.8-flash" };
            options.Tasks["default"] = new() { Model = "flash" };
        });

        var error = Assert.Throws<OptionsValidationException>(() => host.GetRequiredService<IZiarno>());
        Assert.Contains(error.Failures, failure => failure.Contains("File or Application", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("project\n")]
    [InlineData(" project")]
    [InlineData("project\tid")]
    [InlineData("projekt-ą")]
    public void Invalid_project_is_rejected_when_creating_the_provider_client_directly(string? project)
    {
        using var host = Host();
        var options = Options();
        if (project is null) options.Settings.Remove("ProjectId");
        else options.Settings["ProjectId"] = project;
        Assert.Contains("ProjectId", Assert.Single(Provider(host).Validate("vertex", options)));

        var error = Assert.Throws<LlmException>(() => Provider(host).CreateChatClient(new ProviderContext("vertex", options, host)));
        Assert.Equal(LlmErrorKind.InvalidRequest, error.Kind);
    }

    [Fact]
    public void Provider_settings_keep_application_mode_without_an_ADC_path()
    {
        using var host = Host();
        var settings = VertexSettings.From(new ProviderContext("provider-from-app", Options(), host));
        Assert.True(settings.UseApplicationTokens);
        Assert.Equal("provider-from-app", settings.ProviderName);
        Assert.Equal("project-from-application", settings.ProjectId);
        Assert.Equal("", settings.CredentialsPath);
    }

    [Fact]
    public void Gemini_API_keeps_key_authentication_independently_of_Vertex_source()
    {
        using var host = Host();
        var options = Options();
        options.Type = "GeminiApi";
        options.ApiKey = "klucz-nieuzywany-w-sieci";
        options.Settings.Remove("ProjectId");

        Assert.Empty(Provider(host).ValidateCredentials("gemini", options));
        Assert.Empty(Provider(host).Validate("gemini", options));
    }

    [Fact]
    public async Task Providers_receive_distinct_tokens_and_projects_despite_a_shared_ADC_path()
    {
        var source = new Source((provider, _) => ValueTask.FromResult("niesieciowy-token-" + provider));
        using var host = Host(source);
        var tokens = new GoogleAccessTokens(host.GetRequiredService<IHttpClientFactory>(), time: null, source);

        using var first = await Settings("first").CreateRequestAsync(tokens, new Uri("https://aiplatform.googleapis.com/"), "{}", Ct);
        using var second = await Settings("second").CreateRequestAsync(tokens, new Uri("https://aiplatform.googleapis.com/"), "{}", Ct);

        Assert.Equal(["first", "second"], source.Providers);
        Assert.Equal("niesieciowy-token-first", first.Headers.Authorization?.Parameter);
        Assert.Equal("niesieciowy-token-second", second.Headers.Authorization?.Parameter);
        Assert.Equal("project-first", Assert.Single(first.Headers.GetValues("X-Goog-User-Project")));
        Assert.Equal("project-second", Assert.Single(second.Headers.GetValues("X-Goog-User-Project")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("niepoprawny\rtoken")]
    [InlineData("niepoprawny\ntoken")]
    [InlineData("Bearer niesieciowy-token")]
    [InlineData(" niesieciowy-token")]
    [InlineData("niesieciowy-token ")]
    [InlineData("niesieciowy\ttoken")]
    [InlineData("niesieciowy\0token")]
    [InlineData("niesieciowy\u007ftoken")]
    [InlineData("niesieciowy-token-ą")]
    [InlineData("=")]
    [InlineData("=niesieciowy-token")]
    [InlineData("niesieciowy=token")]
    public async Task Invalid_tokens_never_reach_headers_or_error_messages(string? value)
    {
        var source = new Source((_, _) => ValueTask.FromResult(value!));
        using var host = Host(source);
        var tokens = new GoogleAccessTokens(host.GetRequiredService<IHttpClientFactory>(), time: null, source);

        var error = await Assert.ThrowsAsync<LlmException>(() => tokens.GetTokenAsync(Settings("vertex"), Ct).AsTask());

        Assert.Equal(LlmErrorKind.Unauthorized, error.Kind);
        Assert.Equal("vertex", error.Provider);
        Assert.Equal("Google: the application source did not return a valid access token.", error.Message);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("A0-._~+/=")]
    [InlineData("niesieciowy-token===")]
    public async Task Valid_Bearer_syntax_preserves_the_token(string value)
    {
        var source = new Source((_, _) => ValueTask.FromResult(value));
        using var host = Host(source);
        var tokens = new GoogleAccessTokens(host.GetRequiredService<IHttpClientFactory>(), time: null, source);
        Assert.Equal(value, await tokens.GetTokenAsync(Settings("vertex"), Ct));
    }

    [Fact]
    public async Task Source_cancellation_does_not_impersonate_caller_cancellation()
    {
        var source = new Source((_, _) => throw new TaskCanceledException("niesieciowa-wartosc-ktorej-nie-pokazujemy"));
        using var host = Host(source);
        var tokens = new GoogleAccessTokens(host.GetRequiredService<IHttpClientFactory>(), time: null, source);

        var error = await Assert.ThrowsAsync<LlmException>(() => tokens.GetTokenAsync(Settings("vertex"), Ct).AsTask());
        Assert.Equal(LlmErrorKind.Unavailable, error.Kind);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("niesieciowa-wartosc", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(401, LlmErrorKind.Unauthorized)]
    [InlineData(403, LlmErrorKind.Unauthorized)]
    [InlineData(408, LlmErrorKind.Unavailable)]
    [InlineData(429, LlmErrorKind.Unavailable)]
    [InlineData(503, LlmErrorKind.Unavailable)]
    public async Task Source_HTTP_failures_keep_category_and_status_without_sensitive_messages(int status, LlmErrorKind kind)
    {
        var source = new Source((_, _) => throw new HttpRequestException("niesieciowa-wartosc-ktorej-nie-pokazujemy", null, (HttpStatusCode)status));
        using var host = Host(source);
        var tokens = new GoogleAccessTokens(host.GetRequiredService<IHttpClientFactory>(), time: null, source);

        var error = await Assert.ThrowsAsync<LlmException>(() => tokens.GetTokenAsync(Settings("vertex"), Ct).AsTask());
        Assert.Equal(kind, error.Kind);
        Assert.Equal(status, error.StatusCode);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("niesieciowa-wartosc", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Application_source_failure_retries_then_reaches_the_fallback_and_usage_pipeline()
    {
        const string sourceDetail = "szczegol-zrodla-ktorego-nie-logujemy";
        var source = new Source((provider, _) => provider == "first"
            ? throw new IOException(sourceDetail)
            : throw new HttpRequestException(sourceDetail, null, HttpStatusCode.Forbidden));
        await using var host = Host(source, options =>
        {
            options.Retry.BaseDelayMs = 1;
            options.Providers["first"] = Options();
            options.Providers["second"] = Options();
            options.Models["primary"] = new() { Provider = "first", Model = "gemini-3.8-flash" };
            options.Models["backup"] = new() { Provider = "second", Model = "gemini-3.8-flash" };
            options.Tasks["default"] = new() { Model = "primary", Fallback = ["backup"], MaxRetries = 1 };
        });
        using var usage = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Chat()
            .GetResponseAsync("No request will be sent.", cancellationToken: Ct));

        Assert.Equal(["first", "first", "second"], source.Providers);
        Assert.Equal((LlmErrorKind.Unauthorized, "second", "backup"), (error.Kind, error.Provider, error.ModelAlias));
        Assert.DoesNotContain(sourceDetail, error.ToString(), StringComparison.Ordinal);
        var record = Assert.Single(usage.Records, r => !r.Success && r.Operation is null or "chat");
        Assert.Equal(("backup", "second"), (record.Model, record.Provider));
    }

    [Fact]
    public async Task Vertex_bearer_rejection_retries_once_with_a_different_application_token()
    {
        var reads = 0;
        var source = new Source((_, _) => ValueTask.FromResult(++reads == 1 ? "first-token" : "second-token"));
        using var handler = new VertexBearerFault(HttpStatusCode.Unauthorized, announcesInvalidToken: true);
        await using var host = Host(source, configureServices: services => services
            .AddHttpClient(ProviderContext.HttpClientNameFor("vertex"))
            .ConfigurePrimaryHttpMessageHandler(() => handler));
        using var chat = Provider(host).CreateChatClient(new ProviderContext("vertex", Options(), host));

        var response = await chat.GetResponseAsync("Token renewal attempt.", new ChatOptions { ModelId = "gemini-3.8-flash" }, Ct);

        Assert.NotEmpty(response.Messages);
        Assert.Equal(["vertex", "vertex"], source.Providers);
        Assert.Equal(["first-token", "second-token"], handler.SentTokens);
    }

    [Theory]
    [InlineData("embeddings", "vertex-embed-content.json")]
    [InlineData("cache", null)]
    [InlineData("tokens", null)]
    [InlineData("speech", "gemini-function-call.json")]
    public async Task Vertex_bearer_rejection_is_retried_outside_chat_too(string kind, string? fixture)
    {
        var reads = 0;
        var source = new Source((_, _) => ValueTask.FromResult(++reads == 1 ? "first-token" : "second-token"));
        using var handler = new VertexBearerFault(HttpStatusCode.Unauthorized, announcesInvalidToken: true)
        {
            Reply = fixture is null ? "{\"name\":\"cachedContents/1\",\"totalTokens\":7}" : File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture)),
        };
        await using var host = Host(source, configureServices: services => services
            .AddHttpClient(ProviderContext.HttpClientNameFor("vertex"))
            .ConfigurePrimaryHttpMessageHandler(() => handler));
        var http = host.GetRequiredService<IHttpClientFactory>();
        var tokens = new GoogleAccessTokens(http, time: null, source);
        var settings = Settings("vertex") with { CacheInstructionsAboveChars = 100 };
        var options = new ChatOptions { ModelId = "gemini-3.8-flash", Instructions = new string('I', 500) };

        switch (kind)
        {
            case "embeddings":
                var route = new EmbeddingRoute("e", "vertex", GoogleProvider.VertexType, "gemini-embedding-2", null, 128, false, null);
                Assert.Single(await new VertexEmbeddingGenerator(settings, route, tokens, http).GenerateAsync(["tekst"], cancellationToken: Ct));
                break;
            case "cache":
                var body = GeminiRequest.Build([new ChatMessage(ChatRole.User, "Pytanie")], options, "vertex");
                Assert.Equal("cachedContents/1", await new GeminiContextCache(settings, tokens, http).ApplyAsync("gemini-3.8-flash", body, Ct));
                break;
            case "tokens":
                Assert.Equal(7, (await new GeminiTokenCountProvider(settings, tokens, http, null)
                    .CountInputTokensAsync([new ChatMessage(ChatRole.User, "Pytanie")], options, Ct)).Tokens);
                break;
            default:
                Assert.NotEmpty(await GeminiSpeechEndpoint.Vertex(settings, tokens).PostAsync(http, "gemini-3.8-flash", "{}", Ct));
                break;
        }

        Assert.Equal(["first-token", "second-token"], handler.SentTokens);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true, 2)]
    [InlineData(HttpStatusCode.Unauthorized, false, 1)]
    [InlineData(HttpStatusCode.Forbidden, true, 1)]
    public async Task Vertex_keeps_the_rejection_without_a_new_token_or_an_invalid_token_challenge(
        HttpStatusCode status, bool announcesInvalidToken, int expectedReads)
    {
        var source = new Source((_, _) => ValueTask.FromResult("same-token"));
        using var handler = new VertexBearerFault(status, announcesInvalidToken);
        await using var host = Host(source, configureServices: services => services
            .AddHttpClient(ProviderContext.HttpClientNameFor("vertex"))
            .ConfigurePrimaryHttpMessageHandler(() => handler));
        using var chat = Provider(host).CreateChatClient(new ProviderContext("vertex", Options(), host));

        var error = await Assert.ThrowsAsync<LlmException>(() =>
            chat.GetResponseAsync("Refusal attempt.", new ChatOptions { ModelId = "gemini-3.8-flash" }, Ct));

        Assert.Equal(LlmErrorKind.Unauthorized, error.Kind);
        Assert.Equal((int)status, error.StatusCode);
        Assert.Equal(expectedReads, source.Providers.Count);
        Assert.Equal("same-token", Assert.Single(handler.SentTokens));
    }

    private sealed class VertexBearerFault(HttpStatusCode status, bool announcesInvalidToken) : HttpMessageHandler
    {
        public List<string?> SentTokens { get; } = [];

        public string? Reply { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SentTokens.Add(request.Headers.Authorization?.Parameter);
            if (SentTokens.Count > 1 && Reply is not null)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Reply) });
            }

            if (SentTokens.Count > 1)
            {
                var recorded = Path.Combine(AppContext.BaseDirectory, "Fixtures", "gemini-function-call.json");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(File.ReadAllBytes(recorded)) });
            }

            var response = new HttpResponseMessage(status);
            response.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Bearer", announcesInvalidToken
                ? "realm=\"https://accounts.google.com/\", error=\"invalid_token\""
                : "error_description=\"Refusal, error=invalid_token, details\""));
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task Classified_source_refusal_reaches_the_real_provider_without_ADC_or_model_calls()
    {
        var refusal = new LlmException(LlmErrorKind.Unauthorized, "The application source refuses the token.");
        var source = new Source((_, _) => throw refusal);
        using var host = Host(source);
        using var chat = Provider(host).CreateChatClient(new ProviderContext("provider-from-app", Options(), host));

        var error = await Assert.ThrowsAsync<LlmException>(() => chat.GetResponseAsync("Will not be sent.",
            new ChatOptions { ModelId = "gemini-3.8-flash" }, Ct));

        Assert.Same(refusal, error);
        Assert.Equal(["provider-from-app"], source.Providers);
    }

    [Fact]
    public async Task Cancellation_reaches_the_source_and_pre_cancelled_calls_do_not_start_it()
    {
        using var cancellation = new CancellationTokenSource();
        var seen = CancellationToken.None;
        var source = new Source((_, token) => { seen = token; return ValueTask.FromResult("niesieciowy-token"); });
        using var host = Host(source);
        var tokens = new GoogleAccessTokens(host.GetRequiredService<IHttpClientFactory>(), time: null, source);
        await tokens.GetTokenAsync(Settings("vertex"), cancellation.Token);
        Assert.Equal(cancellation.Token, seen);

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tokens.GetTokenAsync(Settings("vertex"), cancellation.Token).AsTask());
        Assert.Single(source.Providers);
    }

    [Fact]
    public async Task Cancellation_during_token_fetch_propagates_the_callers_token()
    {
        using var cancellation = new CancellationTokenSource();
        var source = new Source(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return "Will not be returned.";
        });
        using var host = Host(source);
        var tokens = new GoogleAccessTokens(host.GetRequiredService<IHttpClientFactory>(), time: null, source);
        var pending = tokens.GetTokenAsync(Settings("vertex"), cancellation.Token).AsTask();
        cancellation.Cancel();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Single(source.Providers);
    }

    [Fact]
    public async Task File_mode_never_calls_the_application_source_and_missing_source_never_reads_ADC()
    {
        var source = new Source((_, _) => throw new InvalidOperationException("The application source is not selected."));
        using var host = Host(source);
        var factory = host.GetRequiredService<IHttpClientFactory>();
        var withSource = new GoogleAccessTokens(factory, time: null, source);

        var missingFile = await Assert.ThrowsAsync<LlmException>(() => withSource.GetTokenAsync(Settings("vertex", application: false), Ct).AsTask());
        Assert.Equal(LlmErrorKind.Unauthorized, missingFile.Kind);
        Assert.Empty(source.Providers);

        var withoutSource = new GoogleAccessTokens(factory);
        var missingSource = await Assert.ThrowsAsync<LlmException>(() => withoutSource.GetTokenAsync(Settings("vertex"), Ct).AsTask());
        Assert.Contains("IGoogleAccessTokenSource", missingSource.Message);
        Assert.Equal("vertex", missingSource.Provider);
    }
}
