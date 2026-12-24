using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Budgets;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Explicit model fields in <see cref="LlmException"/>: <see cref="LlmException.ModelAlias"/> (the Ziarno alias),
/// <see cref="LlmException.ProviderModel"/> (the model or deployment at the provider) and <see cref="LlmException.Provider"/> (the
/// provider name from the configuration), for every provider and in every layer (failover, budget, embeddings, decision models, images,
/// speech, moderation classifier), on real sockets of <see cref="FaultyProvider"/> with HTTP errors. The older
/// <see cref="LlmException.Model"/> is the model at the provider, or the alias when there is none.
/// </summary>
public sealed class LlmExceptionModelTests : IDisposable
{
    /// <summary>ADC files created by <see cref="Provider"/>, deleted after the test so that they do not stay in the temporary directory.</summary>
    private readonly List<string> _credentialFiles = [];

    public void Dispose()
    {
        foreach (var file in _credentialFiles)
        {
            try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Error = """{"error":{"message":"zly parametr (test)","type":"invalid_request_error","code":"invalid_value"}}""";

    private static ServiceProvider Host(Action<ZiarnoOptions> configure, Action<IServiceCollection>? services = null)
    {
        var collection = new ServiceCollection();
        services?.Invoke(collection);
        collection.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            configure(o);
        }).AddOpenAI().AddGoogle().AddAnthropic().AddOllama();
        return collection.BuildServiceProvider();
    }

    /// <summary>A provider and a model at the address of a local socket, configured as in an application (address with the provider's API prefix).</summary>
    private void Provider(ZiarnoOptions o, string type, string url, string model)
    {
        if (type == "Vertex")
        {
            // Vertex: an ADC file with token_uri on the local socket. The error already occurs while getting the token (no provider or model in the
            // exception), and the model layer of the pipeline fills in the fields.
            var credentials = Path.Combine(Path.GetTempPath(), $"ziarno-adc-{Guid.NewGuid():N}.json");
            _credentialFiles.Add(credentials);
            File.WriteAllText(credentials, $$"""{"type":"authorized_user","client_id":"x","client_secret":"y","refresh_token":"z","quota_project_id":"projekt-testowy","token_uri":"{{url}}token"}""");
            o.Providers["dostawca"] = new() { Type = type, TimeoutSeconds = 5, Settings = { ["CredentialsPath"] = credentials } };
        }
        else
        {
            o.Providers["dostawca"] = new() { Type = type, Endpoint = type == "OpenAI" ? url + "v1" : url, ApiKey = "nieistotny", TimeoutSeconds = 5 };
        }

        o.Models["model-a"] = new() { Provider = "dostawca", Model = model };
        o.Tasks["t"] = new() { Model = "model-a" };
    }

    [Theory]
    [InlineData("OpenAI", "gpt-6-luna", false)]
    [InlineData("OpenAI", "gpt-6-luna", true)]
    [InlineData("AzureOpenAI", "gpt-6.1-sol-eu", false)]
    [InlineData("AzureOpenAI", "gpt-6.1-sol-eu", true)]
    [InlineData("Anthropic", "claude-haiku-5-5", false)]
    [InlineData("Anthropic", "claude-haiku-5-5", true)]
    [InlineData("Vertex", "gemini-3.8-flash", false)]
    [InlineData("Vertex", "gemini-3.8-flash", true)]
    [InlineData("Ollama", "gemma4:26b", false)]
    [InlineData("Ollama", "gemma4:26b", true)]
    public async Task Chat_every_provider_reports_the_alias_the_provider_model_and_the_provider_name(string type, string model, bool streaming)
    {
        await using var server = new FaultyProvider(FaultyReply.BadRequest(Error));
        await using var host = Host(o => Provider(o, type, server.Url, model));
        var chat = host.GetRequiredService<IZiarno>().Chat("t");

        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            if (streaming)
            {
                await foreach (var _ in chat.GetStreamingResponseAsync("cześć", cancellationToken: Ct))
                {
                }
            }
            else
            {
                await chat.GetResponseAsync("cześć", cancellationToken: Ct);
            }
        });

        Assert.Equal(type == "Vertex" ? LlmErrorKind.Unauthorized : LlmErrorKind.InvalidRequest, error.Kind);
        Assert.Equal(("model-a", model, "dostawca"), (error.ModelAlias, error.ProviderModel, error.Provider));
        Assert.Equal(model, error.Model);   // older field: the model at the provider
        Assert.Equal(1, server.Connections);
    }

    [Fact]
    public async Task Failover_last_model_and_usage_record_with_the_alias_when_both_use_the_same_provider_model()
    {
        // Two aliases on the same provider model: the alias in the failure record must not be guessed from the provider model name (first match).
        await using var first = new FaultyProvider(FaultyReply.ServerError(500, Error));
        await using var second = new FaultyProvider(FaultyReply.ServerError(500, Error));
        await using var host = Host(o =>
        {
            o.Providers["p1"] = new() { Type = "OpenAI", Endpoint = first.Url + "v1", ApiKey = "k", TimeoutSeconds = 5 };
            o.Providers["p2"] = new() { Type = "OpenAI", Endpoint = second.Url + "v1", ApiKey = "k", TimeoutSeconds = 5 };
            o.Models["glowny"] = new() { Provider = "p1", Model = "gpt-6-luna" };
            o.Models["zapas"] = new() { Provider = "p2", Model = "gpt-6-luna" };
            o.Tasks["t"] = new() { Model = "glowny", Fallback = ["zapas"] };
        });
        using var usage = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Chat("t").GetResponseAsync("cześć", cancellationToken: Ct));

        Assert.Equal(("zapas", "gpt-6-luna", "p2"), (error.ModelAlias, error.ProviderModel, error.Provider));
        var record = Assert.Single(usage.Records, r => !r.Success && r.Operation is null or "chat");
        Assert.Equal(("zapas", "p2"), (record.Model, record.Provider));
    }

    [Fact]
    public async Task Budget_alias_is_filled_in_by_the_model_layer()
    {
        await using var server = new FaultyProvider(FaultyReply.Drop());
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 0.000001m));
        await using var host = Host(o =>
        {
            Provider(o, "OpenAI", server.Url, "gpt-6.1-sol");
            o.Models["model-a"].Pricing = new() { InputPerMillion = 2m, OutputPerMillion = 10m };
        }, s => s.AddSingleton<ILlmBudget>(budget));
        using var payer = LlmBudget.For(new BudgetSubject("firma-a"));

        var error = await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Chat("t").GetResponseAsync(new string('x', 4000), cancellationToken: Ct));

        Assert.Equal(LlmErrorKind.BudgetExceeded, error.Kind);
        Assert.Equal(("model-a", "gpt-6.1-sol", "dostawca"), (error.ModelAlias, error.ProviderModel, error.Provider));
        Assert.Equal(0, server.Connections);
    }

    [Fact]
    public async Task Embeddings_name_from_the_configuration_and_the_provider_model()
    {
        await using var server = new FaultyProvider(FaultyReply.BadRequest(Error));
        await using var host = Host(o =>
        {
            o.Providers["openai"] = new() { Type = "OpenAI", Endpoint = server.Url + "v1", ApiKey = "k", TimeoutSeconds = 5 };
            o.Embeddings["wiedza"] = new() { Provider = "openai", Model = "text-embedding-3-large", Dimensions = 1024 };
        });

        var error = await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Embeddings("wiedza").GenerateAsync(["tekst"], cancellationToken: Ct));

        Assert.Equal(("wiedza", "text-embedding-3-large", "openai"), (error.ModelAlias, error.ProviderModel, error.Provider));
    }

    [Fact]
    public async Task Images_and_speech_alias_of_the_task_model()
    {
        await using var server = new FaultyProvider(FaultyReply.BadRequest(Error), FaultyReply.BadRequest(Error));
        await using var host = Host(o =>
        {
            o.Providers["openai"] = new() { Type = "OpenAI", Endpoint = server.Url + "v1", ApiKey = "k", TimeoutSeconds = 5 };
            o.Models["obrazy"] = new() { Provider = "openai", Model = "gpt-image-2" };
            o.Models["glos"] = new() { Provider = "openai", Model = "gpt-4o-mini-tts" };
            o.Images.Tasks["okladka"] = new() { Model = "obrazy" };
            o.Speech.TextToSpeech["lektor"] = new() { Model = "glos", Voice = "coral" };
        });
        var ai = host.GetRequiredService<IZiarno>();

        var image = await Assert.ThrowsAsync<LlmException>(() => ai.Images("okladka").GenerateImagesAsync("liść", cancellationToken: Ct));
        var speech = await Assert.ThrowsAsync<LlmException>(() => ai.TextToSpeech("lektor").GetAudioAsync("Dzień dobry.", cancellationToken: Ct));

        Assert.Equal(("obrazy", "gpt-image-2", "openai"), (image.ModelAlias, image.ProviderModel, image.Provider));
        Assert.Equal(("glos", "gpt-4o-mini-tts", "openai"), (speech.ModelAlias, speech.ProviderModel, speech.Provider));
    }

    [Fact]
    public async Task Moderation_classifier_model_alias()
    {
        await using var server = new FaultyProvider(FaultyReply.BadRequest(Error));
        await using var host = Host(o =>
        {
            o.Providers["openai"] = new() { Type = "OpenAI", Endpoint = server.Url + "v1", ApiKey = "k", TimeoutSeconds = 5 };
            o.Models["omni"] = new() { Provider = "openai", Model = "omni-moderation-latest" };
        });

        var error = await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().ModerationModel("omni").ModerateAsync(["tekst"], Ct));

        Assert.Equal(("omni", "omni-moderation-latest", "openai"), (error.ModelAlias, error.ProviderModel, error.Provider));
    }

    [Fact]
    public void Older_Model_field_and_filling_in_without_overwriting()
    {
        var provider = new LlmException(LlmErrorKind.ServerError, "x", "azure", "gpt-6.1-sol-eu");
        Assert.Equal(("gpt-6.1-sol-eu", "gpt-6.1-sol-eu", (string?)null), (provider.Model, provider.ProviderModel, provider.ModelAlias));

        // An outer layer fills in only empty fields: the alias of the model that actually failed (for example the LLM in a cascade) stays.
        provider.FillModel("sol", "inny", "inny-model").FillModel("jev", null, null);
        Assert.Equal(("sol", "gpt-6.1-sol-eu", "azure"), (provider.ModelAlias, provider.ProviderModel, provider.Provider));

        var aliasOnly = new LlmException(LlmErrorKind.Unavailable, "x") { ModelAlias = "jev" };
        Assert.Equal("jev", aliasOnly.Model);   // no model at the provider, so the alias (as with the circuit breaker)
    }
}
