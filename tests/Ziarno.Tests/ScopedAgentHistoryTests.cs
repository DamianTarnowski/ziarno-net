using System.Text;
using Ziarno.Providers;

namespace Ziarno.Tests;

public sealed class ScopedAgentHistoryTests
{
    private static readonly Uri Gateway = new("http://127.0.0.1:18500/litellm/");
    private static readonly LiteLlmOnlyPolicy Policy = new(Gateway, ["agent"]);

    [Theory]
    [InlineData("v1/chat/completions", """{"model":"lokalny","messages":[]}""")]
    [InlineData("v1/messages", """{"model":"lokalny","messages":[],"max_tokens":40}""")]
    [InlineData("v1/responses", """{"model":"lokalny","input":[],"store":false}""")]
    public async Task Stateless_protocol_allows_an_explicit_request(string path, string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Gateway, path))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        Assert.True(Policy.Allows("agent", request));
        await LiteLlmPinnedRequest.CheckIsolatedHistoryAsync(request, Policy, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("v1/responses", """{"model":"lokalny","input":[]}""")]
    [InlineData("v1/responses", """{"model":"lokalny","input":[],"store":true}""")]
    [InlineData("v1/responses", """{"model":"lokalny","input":[{"type":"item_reference","id":"inny-watek"}],"store":false}""")]
    [InlineData("v1/responses", """{"model":"lokalny","input":[],"store":false,"background":true}""")]
    [InlineData("v1/responses", """{"model":"lokalny","input":[],"store":false,"extra_body":{"conversation":"inna-sprawa"}}""")]
    [InlineData("v1/messages", """{"model":"lokalny","messages":[],"container":"poprzedni-kontekst"}""")]
    [InlineData("v1/chat/completions", """{"model":"lokalny","messages":[],"conversation_id":"inna-sprawa"}""")]
    [InlineData("v1/chat/completions", """{"model":"lokalny","messages":[],"messages":[]}""")]
    [InlineData("v1/responses", """[]""")]
    public async Task Boundary_refuses_implicit_provider_state(string path, string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Gateway, path))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        Assert.True(Policy.Allows("agent", request));
        await Assert.ThrowsAsync<LlmException>(() =>
            LiteLlmPinnedRequest.CheckIsolatedHistoryAsync(request, Policy, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("v1/responses/inna-sprawa")]
    [InlineData("v1/responses?wariant=inny")]
    [InlineData("v1/responses/")]
    public void Selected_gateway_allows_only_the_exact_protocol_path(string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Gateway, path));
        Assert.False(Policy.Allows("agent", request));
    }
}
