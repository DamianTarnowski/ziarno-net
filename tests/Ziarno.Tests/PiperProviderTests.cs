using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Ollama;

namespace Ziarno.Tests;

public sealed class PiperProviderTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("file:///tmp/piper")]
    public void Piper_rejects_an_endpoint_without_HTTP(string? endpoint)
    {
        Assert.NotEmpty(new OllamaProvider().Validate("piper", new() { Type = "Piper", Endpoint = endpoint }));
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(float.NaN)]
    [InlineData(float.Epsilon)]
    public async Task Invalid_speed_does_not_reach_HTTP(float speed)
    {
        using var services = new ServiceCollection().AddHttpClient().BuildServiceProvider();
        var client = new OllamaProvider().CreateTextToSpeechClient(new("piper",
            new() { Type = "Piper", Endpoint = "http://127.0.0.1:9" }, services));
        var error = await Assert.ThrowsAsync<LlmException>(() => client.GetAudioAsync("Próba", new() { Speed = speed }, TestContext.Current.CancellationToken));
        Assert.Equal(LlmErrorKind.InvalidRequest, error.Kind);
    }
}
