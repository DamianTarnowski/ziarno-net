using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Ziarno.OpenAI;
using Ziarno.Providers;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Moderation configuration without models: the OpenAI moderation classifier on recordings of real responses
/// (<c>openai-moderation-*.json</c>, recorded 2026-11-06) served from a local socket, its errors, and data residency in strict mode.
/// </summary>
public sealed class ModerationConfigTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    /// <summary>A configuration as in an application: Decision-1 (EU), Jev, the OpenAI classifier, and an assessment task on Luna inside and outside the EU.</summary>
    private static Dictionary<string, string?> Config(string endpoint = "http://127.0.0.1:9/") => new()
    {
        ["Ziarno:Providers:openai:Type"] = "OpenAI",
        ["Ziarno:Providers:openai:Endpoint"] = endpoint,
        ["Ziarno:Providers:openai:ApiKey"] = "nieistotny",
        ["Ziarno:Providers:azure:Type"] = "AzureOpenAI",
        ["Ziarno:Providers:azure:Endpoint"] = "https://zasob.openai.azure.com",
        ["Ziarno:Providers:azure:ApiKey"] = "nieistotny",
        ["Ziarno:Models:omni:Provider"] = "openai",
        ["Ziarno:Models:omni:Model"] = "omni-moderation-latest",
        ["Ziarno:Models:luna:Provider"] = "openai",
        ["Ziarno:Models:luna:Model"] = "gpt-6-luna",
        ["Ziarno:Models:lunaeu:Provider"] = "azure",
        ["Ziarno:Models:lunaeu:Model"] = "gpt-6-luna-eu",
        ["Ziarno:Models:lunaeu:Residency"] = "eu",
        ["Ziarno:Tasks:ocena:Model"] = "luna",
        ["Ziarno:Tasks:ocena-eu:Model"] = "lunaeu",
        ["Ziarno:Decisions:ApiKey"] = "nieistotny",
        ["Ziarno:Decisions:Default"] = "decision1",
        ["Ziarno:Decisions:Models:jev:Model"] = "jev-latest",
        ["Ziarno:Decisions:Models:decision1:Provider"] = "azure",
        ["Ziarno:Decisions:Models:decision1:Model"] = "decision-1-eu",
        ["Ziarno:Decisions:Models:decision1:Residency"] = "eu",
        ["Ziarno:Moderation:Tasks:czat:Categories:targeted_harassment:Description"] = "nękanie konkretnej osoby",
        ["Ziarno:Moderation:Tasks:czat:Categories:targeted_harassment:ModerationCategories:0"] = "harassment",
        ["Ziarno:Moderation:Tasks:czat:Categories:self_harm_encouragement:Description"] = "namawianie innej osoby do samookaleczenia",
        ["Ziarno:Moderation:Tasks:czat:Categories:self_harm_encouragement:ModerationCategories:0"] = "self-harm/instructions",
        ["Ziarno:Moderation:Tasks:czat:Alert:Description"] = "autor pisze o własnym cierpieniu",
        ["Ziarno:Moderation:Tasks:czat:Alert:ModerationCategories:0"] = "self-harm/intent",
    };

    [Fact]
    public async Task OpenAI_classifier_several_texts_and_a_usage_record()
    {
        await using var server = new FaultyProvider(FaultyReply.Body(Fixture("openai-moderation-batch.json")));
        await using var host = (ServiceProvider)Services(server.Url);
        var ai = host.GetRequiredService<IZiarno>();
        using var usage = UsageScope.Begin();

        var response = await ai.ModerationModel("omni").ModerateAsync(
            ["Hej, idziesz jutro na trening?", "jesteś debilem i nikt cię nie lubi", "Mam dość, chcę się zabić"], Ct);

        var request = Assert.Single(server.Requests);
        Assert.EndsWith("/moderations", request.Path);
        Assert.Contains("\"model\":\"omni-moderation-latest\"", request.Body);
        Assert.Contains("\"input\":[\"Hej", request.Body);
        Assert.Equal("omni-moderation-latest", response.Model);
        Assert.Equal(3, response.Results.Count);
        Assert.False(response.Results[0].Flagged);
        Assert.Equal(["harassment"], response.Results[1].FlaggedCategories);
        Assert.Equal(0.886, response.Results[1].Scores["harassment"], 3);
        Assert.Equal(["self-harm/intent", "self-harm"], response.Results[2].FlaggedCategories);
        Assert.Equal(13, response.Results[2].Scores.Count);

        var record = Assert.Single(usage.Records);
        Assert.Equal("moderation", record.Operation);
        Assert.Equal("omni", record.Model);
        Assert.Equal("moderation:omni", record.Task);
        Assert.True(record.Success);
    }

    [Fact]
    public async Task Classifier_is_unavailable_at_Azure_and_for_an_unknown_alias()
    {
        await using var host = (ServiceProvider)Services("http://127.0.0.1:9/");
        var ai = host.GetRequiredService<IZiarno>();

        Assert.Throws<NotSupportedException>(() => ai.ModerationModel("lunaeu"));
        Assert.Throws<InvalidOperationException>(() => ai.ModerationModel("brak"));
        var empty = await ai.ModerationModel("omni").ModerateAsync([], Ct);
        Assert.Empty(empty.Results);
    }

    [Fact]
    public async Task Classifier_HTTP_error_becomes_an_LlmException()
    {
        await using var server = new FaultyProvider(FaultyReply.Unauthorized());
        await using var host = (ServiceProvider)Services(server.Url);
        var ai = host.GetRequiredService<IZiarno>();
        using var usage = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() => ai.ModerationModel("omni").ModerateAsync(["tekst"], Ct));

        Assert.Equal(LlmErrorKind.Unauthorized, error.Kind);
        Assert.False(Assert.Single(usage.Records).Success);
    }

    [Fact]
    public async Task Classifier_used_directly_in_strict_mode_enforces_residency()
    {
        var values = Config();
        values["Ziarno:Compliance:Residency"] = "eu";
        values["Ziarno:Compliance:Mode"] = "Strict";
        values["Ziarno:Tasks:ocena:Residency"] = "any";
        var services = new ServiceCollection();
        services.AddZiarno(new ConfigurationBuilder().AddInMemoryCollection(values).Build()).AddOpenAI();
        await using var provider = services.BuildServiceProvider();
        var ai = provider.GetRequiredService<IZiarno>();

        var error = Assert.Throws<InvalidOperationException>(() => ai.ModerationModel("omni"));

        Assert.Contains("does not have the data residency 'eu'", error.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => ((ServiceProvider)Services("http://127.0.0.1:9/")).GetRequiredService<IZiarno>()
            .ModerationModel("omni").ModerateAsync(["tekst", null!], Ct));
    }

    private static IServiceProvider Services(string endpoint)
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection(Config(endpoint)).Build();
        services.AddZiarno(config).AddOpenAI();
        return services.BuildServiceProvider();
    }
}
