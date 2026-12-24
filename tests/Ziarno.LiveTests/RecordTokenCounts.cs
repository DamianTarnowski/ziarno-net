using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Tests.Tokens;

namespace Ziarno.LiveTests;

/// <summary>
/// Records the token counting requests and responses used by the offline tests (<c>Ziarno.Tests/Fixtures/tokens/count-*</c>). The counting
/// endpoints are free. Run it only to refresh the recordings: <c>ZIARNO_LIVE=1 ZIARNO_RECORD_FIXTURES=1</c>.
/// </summary>
public sealed class RecordTokenCounts
{
    private static string Fixtures([CallerFilePath] string path = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", "Ziarno.Tests", "Fixtures"));

    [Theory]
    [InlineData("gpt", "openai", "openai", "gpt-6-luna")]
    [InlineData("claude", "anthropic", "anthropic", "claude-haiku-5-5")]
    [InlineData("gemini", "google", "vertex", "gemini-3.8-flash")]
    public async Task Record(string alias, string provider, string file, string model)
    {
        LiveHost.Require(alias);
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ZIARNO_RECORD_FIXTURES") == "1", "Set ZIARNO_RECORD_FIXTURES=1 to refresh the recordings.");
        var ct = TestContext.Current.CancellationToken;
        var recorder = new Recorder();
        await using var services = LiveHost.Build(configureServices: services => services.AddHttpClient($"ziarno-{provider}").AddHttpMessageHandler(() => recorder));
        var counter = services.GetRequiredService<IZiarno>().ModelTokens(alias);

        var count = await counter.CountAsync(TokenCorpus.Conversation(), TokenCorpus.LiveOptions(Fixtures(), model), ct);

        Assert.Null(count.FallbackReason);
        LiveHost.Log($"{model}: {count.Tokens}");
        await File.WriteAllTextAsync(Path.Combine(Fixtures(), "tokens", $"count-{file}-request.json"), recorder.Request, ct);
        await File.WriteAllTextAsync(Path.Combine(Fixtures(), "tokens", $"count-{file}-response.json"), recorder.Response, ct);
    }

    private sealed class Recorder : DelegatingHandler
    {
        public string Request { get; private set; } = "";

        public string Response { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.ToJsonString();
            var response = await base.SendAsync(request, cancellationToken);
            await response.Content.LoadIntoBufferAsync(cancellationToken);
            Response = await response.Content.ReadAsStringAsync(cancellationToken);
            return response;
        }
    }
}
