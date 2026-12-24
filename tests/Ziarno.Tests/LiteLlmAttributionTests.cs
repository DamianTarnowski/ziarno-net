using Ziarno.Providers;

namespace Ziarno.Tests;

public sealed class LiteLlmAttributionTests
{
    [Fact]
    public void Explicit_user_id_is_distinguishable_between_tenants()
    {
        var policy = new LiteLlmAttributionPolicy([new("https://gateway.invalid/v1/")], [], new byte[32], sendUserId: true);
        using var first = new HttpRequestMessage(HttpMethod.Post, "https://gateway.invalid/v1/messages");
        using var second = new HttpRequestMessage(HttpMethod.Post, "https://gateway.invalid/v1/messages");
        policy.Stamp(first, new("spolka-a", "user-42"), null);
        policy.Stamp(second, new("spolka-b", "user-42"), null);
        var a = Assert.Single(first.Headers.GetValues("x-litellm-end-user-id"));
        var b = Assert.Single(second.Headers.GetValues("x-litellm-end-user-id"));
        Assert.EndsWith(":user-42", a, StringComparison.Ordinal);
        Assert.EndsWith(":user-42", b, StringComparison.Ordinal);
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Operation_of_a_previous_tenant_and_an_anonymous_context_have_different_results()
    {
        var policy = new LiteLlmAttributionPolicy([new("https://gateway.invalid/v1/")], [], new byte[32], sendUserId: false);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://gateway.invalid/v1/messages");
        var other = new ZiarnoContext("spolka-b", "user-42") { AiOperation = new("op-a", "syntetyczna") };
        Assert.Equal(ChatRecoveryMode.Stop, Assert.Throws<LlmException>(() => policy.Stamp(request, other, "spolka-a")).ChatRecovery);
        policy.Stamp(request, new(" ", "user-42"), null);
        Assert.False(request.Headers.Contains("x-litellm-end-user-id"));
        Assert.Equal("attribution:incomplete", Assert.Single(request.Headers.GetValues("x-litellm-tags")));
    }

    [Fact]
    public async Task Enabled_redirect_on_the_terminal_client_blocks_attribution_before_the_network()
    {
        var registry = new LiteLlmAttributionRegistry();
        registry.Update(new([new("https://gateway.invalid/v1")], [], new byte[32], sendUserId: false));
        using var handler = new LiteLlmAttributionHandler(registry) { InnerHandler = new HttpClientHandler { AllowAutoRedirect = true } };
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<LlmException>(() => client.GetAsync("https://gateway.invalid/v1/models", TestContext.Current.CancellationToken));
        Assert.Equal(ChatRecoveryMode.Stop, error.ChatRecovery);
    }
}
