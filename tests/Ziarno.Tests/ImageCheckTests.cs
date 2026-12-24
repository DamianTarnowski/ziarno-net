using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Ziarno.OpenAI;
using Ziarno.Providers;
using Ziarno.Testing;

namespace Ziarno.Tests;

#pragma warning disable MEAI001 // obrazy w MEAI są eksperymentalne

/// <summary>
/// Image task checks in <c>ai.CheckAsync()</c> on <see cref="FaultyProvider"/> with recordings of real responses
/// (<c>Fixtures/images/*-probe-*</c>, <c>*-count-tokens-*</c>): OpenAI and Azure use <c>n: 0</c> without generating, Gemini uses
/// <c>countTokens</c>; also the fallback when a deployment is missing, disabled billing, the timeout, and a provider without a free
/// check, which generates one image in low quality.
/// </summary>
public sealed class ImageCheckTests
{
    private static readonly ModelPricing GptImage2 = new()
    {
        InputPerMillion = 5.00m, CachedInputPerMillion = 1.25m, OutputPerMillion = 10.00m, ImageInputPerMillion = 8.00m, CachedImageInputPerMillion = 2.00m, ImageOutputPerMillion = 30.00m,
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "images", name));

    [Fact]
    public async Task OpenAI_check_without_generating_through_n_0()
    {
        await using var server = new FaultyProvider(FaultyReply.Status(400, Fixture("openai-probe-gpt-image-2.json")));
        using var host = Host(o =>
        {
            Provider(o, "openai", "OpenAI", server.Url + "v1");
            o.Models["obraz2"] = new() { Provider = "openai", Model = "gpt-image-2", Pricing = GptImage2 };
            o.Images.Tasks["okladka"] = new() { Model = "obraz2", Quality = "medium" };
        });
        using var usage = UsageScope.Begin();

        var checks = await host.GetRequiredService<IZiarno>().CheckAsync(cancellationToken: Ct);

        var check = Assert.Single(checks, c => c.Kind == "image");
        Assert.True(check.Ok, check.Error);
        Assert.Equal("okladka", check.Name);
        Assert.Equal("obraz2", check.AnsweredBy);
        Assert.Equal(0m, check.Cost);
        var request = Assert.Single(server.Requests);
        Assert.Equal("/v1/images/generations", request.Path);
        var body = JsonNode.Parse(request.Body)!;
        Assert.Equal(0, (int)body["n"]!);
        Assert.Equal("gpt-image-2", (string?)body["model"]);
        Assert.Null(body["quality"]);   // no task settings: nothing is generated
        Assert.Empty(usage.Records);    // free: no usage record
    }

    [Fact]
    public async Task Missing_Azure_deployment_fallback_answers_and_the_model_state_is_unchanged()
    {
        await using var azure = new FaultyProvider(FaultyReply.Status(404, Fixture("azure-probe-missing-deployment.json")));
        await using var openai = new FaultyProvider(FaultyReply.Status(400, Fixture("azure-probe-gpt-image-1.5-eu.json")));
        using var host = Host(o =>
        {
            Provider(o, "azure", "AzureOpenAI", azure.Url.TrimEnd('/'));
            Provider(o, "openai", "OpenAI", openai.Url + "v1");
            o.Models["eu"] = new() { Provider = "azure", Model = "gpt-image-brak", Pricing = GptImage2 };
            o.Models["obraz2"] = new() { Provider = "openai", Model = "gpt-image-2", Pricing = GptImage2 };
            o.Images.Tasks["plakat"] = new() { Model = "eu", Fallback = ["obraz2"] };
        });
        var ai = host.GetRequiredService<IZiarno>();

        var check = Assert.Single(await ai.CheckAsync(cancellationToken: Ct), c => c.Kind == "image");

        Assert.True(check.Ok, check.Error);
        Assert.Equal("obraz2", check.AnsweredBy);   // the task works but its primary model does not, same as the chat check
        Assert.Equal("/openai/v1/images/generations", Assert.Single(azure.Requests).Path);
        Assert.Equal("gpt-image-brak", (string?)JsonNode.Parse(azure.Requests[0].Body)!["model"]);
        Assert.Contains(ai.ModelStatuses(), s => s.Model == "eu" && s.State == ModelState.Healthy);   // the check does not switch traffic
    }

    [Fact]
    public async Task Chat_model_instead_of_an_image_model_fails_with_a_description()
    {
        await using var server = new FaultyProvider(FaultyReply.Status(400, Fixture("openai-probe-gpt-6-luna.json")));
        using var host = Host(o =>
        {
            Provider(o, "openai", "OpenAI", server.Url + "v1");
            o.Models["pomylka"] = new() { Provider = "openai", Model = "gpt-6-luna" };
            o.Images.Tasks["okladka"] = new() { Model = "pomylka" };
        });

        var check = Assert.Single(await host.GetRequiredService<IZiarno>().CheckAsync(cancellationToken: Ct), c => c.Kind == "image");

        Assert.False(check.Ok);
        Assert.StartsWith("InvalidRequest:", check.Error, StringComparison.Ordinal);
        Assert.Contains("gpt-6-luna", check.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gemini_countTokens_and_disabled_billing_as_QuotaExhausted()
    {
        await using var ok = new FaultyProvider(FaultyReply.Body(Fixture("gemini-count-tokens-lite-image.json")));
        await using var billing = new FaultyProvider(FaultyReply.Status(403, Fixture("vertex-count-tokens-billing-disabled.json")));
        using var host = Host(o =>
        {
            Provider(o, "gemini", "GeminiApi", ok.Url + "v1beta");
            Provider(o, "bez-rozliczen", "GeminiApi", billing.Url + "v1beta");
            o.Models["lite"] = new() { Provider = "gemini", Model = "gemini-3.1-flash-lite-image" };
            o.Models["zamkniety"] = new() { Provider = "bez-rozliczen", Model = "gemini-3.1-flash-image" };
            o.Images.Tasks["plakat"] = new() { Model = "lite", AspectRatio = "3:2", Resolution = "2K" };
            o.Images.Tasks["stary"] = new() { Model = "zamkniety" };
        });

        var checks = (await host.GetRequiredService<IZiarno>().CheckAsync(cancellationToken: Ct)).Where(c => c.Kind == "image").ToDictionary(c => c.Name);

        Assert.True(checks["plakat"].Ok, checks["plakat"].Error);
        Assert.Equal(0m, checks["plakat"].Cost);
        var request = Assert.Single(ok.Requests);
        Assert.Equal("/v1beta/models/gemini-3.1-flash-lite-image:countTokens", request.Path);
        Assert.Null(JsonNode.Parse(request.Body)!["generationConfig"]);   // no image generation
        Assert.False(checks["stary"].Ok);
        Assert.StartsWith("QuotaExhausted:", checks["stary"].Error, StringComparison.Ordinal);
        Assert.Contains("billing", checks["stary"].Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Silent_provider_ends_after_CheckTimeoutSeconds_of_the_task()
    {
        await using var silent = new FaultyProvider(FaultyReply.Silent());
        using var host = Host(o =>
        {
            Provider(o, "openai", "OpenAI", silent.Url + "v1");
            o.Models["obraz2"] = new() { Provider = "openai", Model = "gpt-image-2" };
            o.Images.Tasks["okladka"] = new() { Model = "obraz2", CheckTimeoutSeconds = 1 };
        });
        var watch = Stopwatch.StartNew();

        var check = Assert.Single(await host.GetRequiredService<IZiarno>().CheckAsync(cancellationToken: Ct), c => c.Kind == "image");

        Assert.False(check.Ok);
        Assert.Equal("no response within 1 s", check.Error);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"{watch.Elapsed.TotalMilliseconds:0} ms");
    }

    [Fact]
    public void Image_check_timeout_works_as_in_speech()
    {
        ImageModelRoute Model(string alias) => new(alias, "openai", "OpenAI", alias, null, false);
        ImageTaskRoute Route(ImageTaskOptions settings, int models = 1) => new("t", [.. Enumerable.Range(0, models).Select(i => Model($"m{i}"))], settings);

        Assert.Equal(TimeSpan.FromSeconds(7), ZiarnoChecks.ImageCheckTimeout(Route(new() { CheckTimeoutSeconds = 7 }), TimeSpan.FromSeconds(30)));
        Assert.Equal(TimeSpan.FromSeconds(30), ZiarnoChecks.ImageCheckTimeout(Route(new() { TimeoutSeconds = 300 }), TimeSpan.FromSeconds(30)));
        Assert.Equal(TimeSpan.FromSeconds(255), ZiarnoChecks.ImageCheckTimeout(Route(new() { TimeoutSeconds = 120 }, models: 2)));
        Assert.Equal(TimeSpan.FromSeconds(60), ZiarnoChecks.ImageCheckTimeout(Route(new())));
    }

    [Fact]
    public async Task Task_list_selects_an_image_task_by_name_and_the_timeout_is_validated()
    {
        await using var server = new FaultyProvider(FaultyReply.Status(400, Fixture("openai-probe-gpt-image-2.json")));
        using var host = Host(o =>
        {
            Provider(o, "openai", "OpenAI", server.Url + "v1");
            o.Models["obraz2"] = new() { Provider = "openai", Model = "gpt-image-2" };
            o.Images.Tasks["okladka"] = new() { Model = "obraz2" };
            o.Images.Tasks["plakat"] = new() { Model = "obraz2" };
        });

        var checks = await host.GetRequiredService<IZiarno>().CheckAsync(["okladka"], cancellationToken: Ct);

        var check = Assert.Single(checks);   // without the chat "unknown task" and without the second image task
        Assert.Equal(("image", "okladka", true), (check.Kind, check.Name, check.Ok));
        Assert.Single(server.Requests);

        var error = Assert.Throws<OptionsValidationException>(() =>
        {
            using var bad = Host(o =>
            {
                Provider(o, "openai", "OpenAI", "http://127.0.0.1:1/v1");
                o.Models["obraz2"] = new() { Provider = "openai", Model = "gpt-image-2" };
                o.Images.Tasks["okladka"] = new() { Model = "obraz2", CheckTimeoutSeconds = 0 };
            });
            _ = bad.GetRequiredService<IOptions<ZiarnoOptions>>().Value;
        });
        Assert.Contains("Images:Tasks:okladka:CheckTimeoutSeconds", string.Join("\n", error.Failures), StringComparison.Ordinal);
    }

    [Fact]
    public void Response_to_n_0_is_recognized_on_recordings()
    {
        Assert.True(OpenAIImageGenerator.IsProbeAccepted(400, Fixture("openai-probe-gpt-image-2.json")));
        Assert.True(OpenAIImageGenerator.IsProbeAccepted(400, Fixture("openai-probe-gpt-image-1-mini.json")));   // a model being retired on December 1, 2026: the same response
        Assert.True(OpenAIImageGenerator.IsProbeAccepted(400, Fixture("azure-probe-gpt-image-1.5-eu.json")));
        Assert.False(OpenAIImageGenerator.IsProbeAccepted(400, Fixture("openai-probe-gpt-6-luna.json")));   // param: model
        Assert.False(OpenAIImageGenerator.IsProbeAccepted(404, Fixture("azure-probe-missing-deployment.json")));
        Assert.False(OpenAIImageGenerator.IsProbeAccepted(400, "not JSON"));
        Assert.True(OpenAIImageGenerator.IsProbeAccepted(200, "{}"));
    }

    [Fact]
    public async Task Provider_without_a_free_check_generates_one_low_quality_image()
    {
        await using var server = new FaultyProvider(FaultyReply.Body(Fixture("openai-generation-gpt-image-2.json")));
        using var host = Host(o =>
        {
            Provider(o, "wlasny", NoProbeProvider.TypeName, server.Url + "v1");
            o.Models["obrazy"] = new() { Provider = "wlasny", Model = "gpt-image-2", Pricing = GptImage2 };
            o.Images.Tasks["okladka"] = new() { Model = "obrazy", Quality = "high", Count = 3 };
        }, builder => builder.AddProvider<NoProbeProvider>());
        using var usage = UsageScope.Begin();

        var check = Assert.Single(await host.GetRequiredService<IZiarno>().CheckAsync(cancellationToken: Ct), c => c.Kind == "image");

        Assert.True(check.Ok, check.Error);
        Assert.Equal("obrazy", check.AnsweredBy);
        Assert.Equal(0.006m, check.Cost);   // cost from the gpt-image-2 low recording (24/196 tokens)
        var body = JsonNode.Parse(Assert.Single(server.Requests).Body)!;
        Assert.Equal(1, (int)body["n"]!);           // one image instead of the three from the task
        Assert.Equal("low", (string?)body["quality"]);   // low quality instead of high from the task
        var record = Assert.Single(usage.Records);
        Assert.Equal(("image-generation", ZiarnoChecks.Payer.Tenant), (record.Operation, record.Tenant));
    }

    [Fact]
    public async Task Image_from_a_fallback_without_a_check_is_generated_only_on_it_without_returning_to_the_primary()
    {
        // Generating through the whole route would return to the primary model (already checked) and change its state.
        await using var azure = new FaultyProvider(FaultyReply.Status(404, Fixture("azure-probe-missing-deployment.json")));
        await using var custom = new FaultyProvider(FaultyReply.Body(Fixture("openai-generation-gpt-image-2.json")));
        using var host = Host(o =>
        {
            Provider(o, "azure", "AzureOpenAI", azure.Url.TrimEnd('/'));
            Provider(o, "wlasny", NoProbeProvider.TypeName, custom.Url + "v1");
            o.Models["eu"] = new() { Provider = "azure", Model = "gpt-image-brak", Pricing = GptImage2 };
            o.Models["obrazy"] = new() { Provider = "wlasny", Model = "gpt-image-2", Pricing = GptImage2 };
            o.Images.Tasks["okladka"] = new() { Model = "eu", Fallback = ["obrazy"] };
        }, builder => builder.AddProvider<NoProbeProvider>());
        var ai = host.GetRequiredService<IZiarno>();

        var check = Assert.Single(await ai.CheckAsync(cancellationToken: Ct), c => c.Kind == "image");

        Assert.True(check.Ok, check.Error);
        Assert.Equal("obrazy", check.AnsweredBy);
        Assert.Equal(0, (int)JsonNode.Parse(Assert.Single(azure.Requests).Body)!["n"]!);   // primary: only the free check
        Assert.Single(custom.Requests);
        Assert.Contains(ai.ModelStatuses(), s => s.Model == "eu" && s.State == ModelState.Healthy);
    }

    /// <summary>Custom image provider (OpenAI underneath, real HTTP to a local server) without a free check.</summary>
    private sealed class NoProbeProvider : IZiarnoProvider
    {
        public const string TypeName = "BezSprawdzenia";

        private readonly OpenAIProvider _inner = new();

        public IReadOnlyCollection<string> Types { get; } = [TypeName];

        public IChatClient CreateChatClient(ProviderContext context) => throw new NotSupportedException();

        public ImageCapabilities? ImageCapabilities(ProviderOptions options) => _inner.ImageCapabilities(options);

        public IImageGenerator CreateImageGenerator(ProviderContext context) => new HiddenProbe(_inner.CreateImageGenerator(context));

        private sealed class HiddenProbe(IImageGenerator inner) : DelegatingImageGenerator(inner)
        {
            public override object? GetService(Type serviceType, object? serviceKey = null) =>
                serviceType == typeof(IImageModelProbe) ? null : base.GetService(serviceType, serviceKey);
        }
    }

    private static void Provider(ZiarnoOptions o, string name, string type, string endpoint)
    {
        o.Retry.MaxRetries = 0;
        o.Providers[name] = new() { Type = type, Endpoint = endpoint, ApiKey = "k", TimeoutSeconds = 5 };
    }

    private static ServiceProvider Host(Action<ZiarnoOptions> configure, Action<ZiarnoBuilder>? builder = null)
    {
        var services = new ServiceCollection();
        var ziarno = services.AddZiarno(configure).AddOpenAI().AddGoogle();
        builder?.Invoke(ziarno);
        return services.BuildServiceProvider();
    }
}
