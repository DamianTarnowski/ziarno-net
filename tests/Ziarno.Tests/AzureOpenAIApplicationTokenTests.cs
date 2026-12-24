using Microsoft.Extensions.DependencyInjection;
using Ziarno.OpenAI;
using Ziarno.Providers;

namespace Ziarno.Tests;

public sealed class AzureOpenAIApplicationTokenTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class TokenSource(Func<CancellationToken, string> provide) : IAzureOpenAIAccessTokenSource
    {
        public List<string> Aliases { get; } = [];

        public ValueTask<string> GetAccessTokenAsync(string providerName, CancellationToken cancellationToken)
        {
            Aliases.Add(providerName);
            return ValueTask.FromResult(provide(cancellationToken));
        }
    }

    [Fact]
    public async Task Application_token_is_read_for_every_request_and_takes_precedence_over_the_key()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var options = AzureOptions();
        var number = 0;
        var source = new TokenSource(_ => "test-token-" + ++number);
        var provider = new OpenAIProvider(source);
        Assert.Empty(provider.ValidateCredentials("primary", options));

        var settings = OpenAISettings.From(new ProviderContext("primary", options, services), source);
        using var first = await settings.CreateRequestAsync("responses", "{}", stream: true, Ct);
        using var second = await settings.CreateRequestAsync(HttpMethod.Post, "embeddings", null, Ct);
        Assert.Equal(["primary", "primary"], source.Aliases);
        Assert.Equal("Bearer", first.Headers.Authorization?.Scheme);
        Assert.Equal("test-token-1", first.Headers.Authorization?.Parameter);
        Assert.Equal("test-token-2", second.Headers.Authorization?.Parameter);
        Assert.False(first.Headers.Contains("api-key"));
        Assert.Contains(first.Headers.Accept, value => value.MediaType == "text/event-stream");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Registered_source_does_not_change_authentication_unless_tokens_are_selected(bool azure)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var provider = new ProviderOptions
        {
            Type = azure ? "AzureOpenAI" : "OpenAI",
            Endpoint = azure ? "https://resource.openai.azure.com" : null,
            ApiKey = "test-key",
        };
        var source = new TokenSource(_ => throw new InvalidOperationException("The source is not selected."));
        var settings = OpenAISettings.From(new ProviderContext("regular", provider, services), source);
        using var request = await settings.CreateRequestAsync("responses", "{}", stream: false, Ct);
        Assert.Empty(source.Aliases);
        if (azure)
        {
            Assert.Equal("test-key", Assert.Single(request.Headers.GetValues("api-key")));
        }
        else
        {
            Assert.Equal("test-key", request.Headers.Authorization?.Parameter);
        }
    }

    [Fact]
    public async Task Missing_source_or_invalid_token_stops_the_request_before_sending()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var options = AzureOptions();
        var provider = new OpenAIProvider();
        Assert.Contains(provider.ValidateCredentials("primary", options), error =>
            error.Contains(nameof(IAzureOpenAIAccessTokenSource), StringComparison.Ordinal));
        var context = new ProviderContext("primary", options, services);
        var absent = OpenAISettings.From(context);
        var invalid = OpenAISettings.From(context, new TokenSource(_ => "nieprawidlowy token"));
        foreach (var settings in new[] { absent, invalid })
        {
            var error = await Assert.ThrowsAsync<LlmException>(() =>
                settings.CreateRequestAsync("responses", "{}", stream: false, Ct).AsTask());
            Assert.Equal(LlmErrorKind.Unauthorized, error.Kind);
            Assert.Equal("primary", error.Provider);
        }
    }

    [Fact]
    public async Task Source_error_does_not_pass_on_a_message_with_data_and_cancellation_reaches_the_caller()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var context = new ProviderContext("primary", AzureOptions(), services);
        var unsafeSource = new TokenSource(_ => throw new InvalidOperationException("test-secret-not-for-logs"));
        var settings = OpenAISettings.From(context, unsafeSource);
        var error = await Assert.ThrowsAsync<LlmException>(() => settings.GetBearerTokenAsync(Ct).AsTask());
        Assert.Equal(LlmErrorKind.Unavailable, error.Kind);
        Assert.DoesNotContain("test-secret-not-for-logs", error.ToString(), StringComparison.Ordinal);
        Assert.Null(error.InnerException);

        var cancellable = OpenAISettings.From(context, new TokenSource(token =>
        {
            token.ThrowIfCancellationRequested();
            return "unused";
        }));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancellable.GetBearerTokenAsync(stop.Token).AsTask());
    }

    [Theory]
    [InlineData("OpenAI", "https://api.openai.com")]
    [InlineData("AzureOpenAI", "http://resource.openai.azure.com")]
    [InlineData("AzureOpenAI", "https://name@resource.openai.azure.com")]
    public void Application_token_requires_Azure_and_a_safe_address(string type, string endpoint)
    {
        var options = AzureOptions();
        options.Type = type;
        options.Endpoint = endpoint;
        Assert.NotEmpty(new OpenAIProvider().Validate("primary", options));
    }

    private static ProviderOptions AzureOptions() => new()
    {
        Type = "AzureOpenAI", Endpoint = "https://resource.openai.azure.com", ApiKey = "test-key",
        Settings = { ["TokenSource"] = "Application" },
    };
}
