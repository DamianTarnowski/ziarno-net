using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.OpenAI;
using Ziarno.Testing;

#pragma warning disable ZIARNO030 // Sprawdzamy lokalny kontrakt App Service.

namespace Ziarno.Tests;

public sealed class AzureAppServiceIdentityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Local_endpoint_selects_the_identity_and_refreshes_the_token_once_for_many_requests()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var clock = new TestClock(now);
        var clientId = Guid.Parse("3fa85f64-5717-4562-b3fc-2c963f66afa6");
        var options = new AzureAppServiceIdentityOptions { ClientId = clientId, Resource = "https://ai.azure.com" };
        const string Header = "local-protocol-fixture";
        await using var endpoint = FaultyProvider.Create(FaultyScriptExhaustion.FailOnExhaustion,
            TokenReply("first-token", now.AddMinutes(10)), TokenReply("second-token", now.AddMinutes(20)));
        using var source = new AzureAppServiceAccessTokens(AzureAppServiceAccessTokens.BuildQuery(options), clock,
            () => (endpoint.Url + "MSI/token", Header));

        var calls = Enumerable.Range(0, 12).Select(_ => source.GetAccessTokenAsync("foundry", Ct).AsTask());
        Assert.All(await Task.WhenAll(calls), token => Assert.Equal("first-token", token));
        var first = Assert.Single(endpoint.Requests);
        Assert.Equal("GET", first.Method);
        Assert.Equal(Header, first.Headers["X-IDENTITY-HEADER"]);
        Assert.Contains("/MSI/token?api-version=2019-08-01", first.Path, StringComparison.Ordinal);
        Assert.Contains("resource=https://ai.azure.com", Uri.UnescapeDataString(first.Path), StringComparison.Ordinal);
        Assert.Contains("client_id=" + clientId.ToString("D"), first.Path, StringComparison.Ordinal);

        clock.Now = now.AddMinutes(7);
        Assert.Equal("first-token", await source.GetAccessTokenAsync("druga-trasa", Ct));
        Assert.Single(endpoint.Requests);
        clock.Now = now.AddMinutes(9);
        Assert.Equal("second-token", await source.GetAccessTokenAsync("foundry", Ct));
        Assert.Equal(2, endpoint.Requests.Count);
    }

    [Fact]
    public async Task Configuration_and_response_errors_do_not_reveal_the_header_or_the_body()
    {
        var query = AzureAppServiceAccessTokens.BuildQuery(new AzureAppServiceIdentityOptions());
        const string Protected = "local-secret-sentinel";
        using var absent = new AzureAppServiceAccessTokens(query, TimeProvider.System, () => (null, Protected));
        var missing = await Assert.ThrowsAsync<LlmException>(() => absent.GetAccessTokenAsync("foundry", Ct).AsTask());
        Assert.Equal(LlmErrorKind.Unauthorized, missing.Kind);
        Assert.DoesNotContain(Protected, missing.ToString(), StringComparison.Ordinal);

        await using var endpoint = FaultyProvider.Create(FaultyScriptExhaustion.FailOnExhaustion,
            FaultyReply.RateLimited(TimeSpan.FromSeconds(3), "{\"error\":\"" + Protected + "\"}"),
            FaultyReply.Body(Protected));
        using var source = new AzureAppServiceAccessTokens(query, TimeProvider.System, () => (endpoint.Url, Protected));
        var rateLimit = await Assert.ThrowsAsync<LlmException>(() => source.GetAccessTokenAsync("foundry", Ct).AsTask());
        Assert.Equal(LlmErrorKind.RateLimited, rateLimit.Kind);
        Assert.Equal(TimeSpan.FromSeconds(3), rateLimit.RetryAfter);
        var malformed = await Assert.ThrowsAsync<LlmException>(() => source.GetAccessTokenAsync("foundry", Ct).AsTask());
        Assert.Equal(LlmErrorKind.Unavailable, malformed.Kind);
        Assert.DoesNotContain(Protected, rateLimit.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Protected, malformed.ToString(), StringComparison.Ordinal);
        Assert.All(endpoint.Requests, request => Assert.DoesNotContain("client_id", request.Path, StringComparison.Ordinal));
    }

    [Fact]
    public void Registration_keeps_a_custom_source_and_bypasses_HTTP_factory_settings()
    {
        var direct = new ExistingSource();
        var registrations = new ServiceCollection();
        registrations.AddSingleton<IAzureOpenAIAccessTokenSource>(direct);
        registrations.AddAzureAppServiceOpenAITokens();
        using var services = registrations.BuildServiceProvider();
        Assert.Same(direct, services.GetRequiredService<IAzureOpenAIAccessTokenSource>());

        var factoryDefaults = new ServiceCollection();
        factoryDefaults.AddAzureAppServiceOpenAITokens();
        factoryDefaults.ConfigureHttpClientDefaults(builder =>
            builder.ConfigurePrimaryHttpMessageHandler(() => throw new InvalidOperationException("The shared factory was used.")));
        using var standalone = factoryDefaults.BuildServiceProvider();
        Assert.IsType<AzureAppServiceAccessTokens>(standalone.GetRequiredService<IAzureOpenAIAccessTokenSource>());
    }

    [Theory]
    [InlineData(" https://ai.azure.com")]
    [InlineData("https://ai.azure.com\n")]
    [InlineData("http://ai.azure.com")]
    public void Invalid_resource_address_is_rejected_at_registration(string resource)
    {
        var registrations = new ServiceCollection();
        Assert.Throws<ArgumentException>(() =>
            registrations.AddAzureAppServiceOpenAITokens(new AzureAppServiceIdentityOptions { Resource = resource }));
    }

    [Fact]
    public async Task Redirect_from_the_endpoint_does_not_send_the_header_to_the_target()
    {
        await using var target = FaultyProvider.Create(FaultyScriptExhaustion.FailOnExhaustion, FaultyReply.Body("{}"));
        using var redirect = new TcpListener(IPAddress.Loopback, 0);
        redirect.Start();
        var response = SendRedirectAsync(redirect, target.Url, Ct);
        var address = $"http://127.0.0.1:{((IPEndPoint)redirect.LocalEndpoint).Port}/MSI/token";
        using var source = new AzureAppServiceAccessTokens(
            AzureAppServiceAccessTokens.BuildQuery(new AzureAppServiceIdentityOptions()), TimeProvider.System, () => (address, "local-header"));
        var error = await Assert.ThrowsAsync<LlmException>(() => source.GetAccessTokenAsync("foundry", Ct).AsTask());
        Assert.Equal(307, error.StatusCode);
        await response.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Empty(target.Requests);
    }

    private static async Task SendRedirectAsync(TcpListener listener, string target, CancellationToken cancellationToken)
    {
        using var peer = await listener.AcceptTcpClientAsync(cancellationToken);
        await using var network = peer.GetStream();
        using var request = new StreamReader(network, Encoding.ASCII, leaveOpen: true);
        while (await request.ReadLineAsync(cancellationToken) is { Length: > 0 })
        {
        }
        var response = Encoding.ASCII.GetBytes($"HTTP/1.1 307 Temporary Redirect\r\nLocation: {target}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        await network.WriteAsync(response, cancellationToken);
    }

    private static FaultyReply TokenReply(string token, DateTimeOffset expiry) =>
        FaultyReply.Body($$"""{"access_token":"{{token}}","expires_on":"{{expiry.ToUnixTimeSeconds()}}","token_type":"Bearer"}""");

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ExistingSource : IAzureOpenAIAccessTokenSource
    {
        public ValueTask<string> GetAccessTokenAsync(string providerName, CancellationToken cancellationToken) =>
            ValueTask.FromResult("existing-test-credential");
    }
}
