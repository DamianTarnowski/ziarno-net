using System.Buffers.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Ziarno.Budgets;
using Ziarno.Testing;
using Ziarno.Video;

namespace Ziarno.Tests;

/// <summary>
/// A video operation collected with a changed configuration, and a generator shared by its callers. The provider responses are the Gemini
/// Omni recordings from <c>Fixtures/video</c> with the MP4 bytes replaced.
/// </summary>
public sealed class VideoHandleTests
{
    private const string OriginalModel = "gemini-omni-1.2-flash";
    private const decimal OriginalCost = 0.0712365m;   // of the recorded usage at the prices of Host

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly BudgetSubject Payer = new("tenant-1", "user-1");

    [Fact]
    public async Task Operation_is_polled_and_priced_as_the_model_it_was_started_with()
    {
        await using var omni = Omni();
        var handle = await StartAsync(omni);
        await using var after = Host(omni.Url, configure: o =>
        {
            o.Models["omni"].Model = "gemini-omni-2-flash";
            o.Models["omni"].Pricing = new ModelPricing { InputPerMillion = 50m, OutputPerMillion = 300m, VideoOutputPerMillion = 300m };
        });
        using var usage = UsageScope.Begin();

        var finished = await after.GetRequiredService<IZiarno>().Video("clip").GetVideoAsync(handle, Ct);

        Assert.Equal(VideoOperationStatus.Completed, finished.Status);
        Assert.Equal(OriginalModel, finished.ModelId);
        var record = Assert.Single(usage.Records);
        Assert.Equal(OriginalModel, record.ProviderModelId);
        Assert.Equal(OriginalCost, record.Cost);
    }

    [Fact]
    public async Task Operation_of_another_provider_is_refused_before_polling()
    {
        await using var omni = Omni();
        var handle = await StartAsync(omni);
        await using var after = Host(omni.Url, configure: o =>
        {
            o.Providers["other"] = o.Providers["g"];
            o.Models["omni"].Provider = "other";
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            after.GetRequiredService<IZiarno>().Video("clip").GetVideoAsync(handle, Ct));

        Assert.Contains("'other'", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, omni.Connections);
    }

    [Fact]
    public async Task Handle_without_the_model_and_the_prices_is_still_collected()
    {
        await using var omni = Omni();
        var handle = await StartAsync(omni);
        var earlier = Without(handle, "prv", "mid", "prc");
        await using var after = Host(omni.Url);
        using var usage = UsageScope.Begin();

        var finished = await after.GetRequiredService<IZiarno>().Video("clip").GetVideoAsync(earlier, Ct);

        Assert.Equal(VideoOperationStatus.Completed, finished.Status);
        Assert.Equal(OriginalCost, Assert.Single(usage.Records).Cost);
    }

    [Fact]
    public async Task Reservation_that_cannot_be_restored_is_an_error_and_the_clip_can_be_collected_later()
    {
        await using var omni = new FaultyProvider(
            FaultyReply.Body(Fixture("omni-text-1-start.json")),
            FaultyReply.Body(Fixture("omni-text-3-completed.json")),
            FaultyReply.Body(Fixture("omni-text-3-completed.json")));
        var tenant = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        var original = new CompositeLlmBudget([BudgetTier.PassThrough("tenant", tenant)]);
        using var payer = LlmBudget.For(Payer);
        var handle = await StartAsync(omni, original);
        using var usage = UsageScope.Begin();

        // The tier got another name in the configuration, so the durable state does not match it.
        await using (var renamed = Host(omni.Url, new CompositeLlmBudget([BudgetTier.PassThrough("company", tenant)])))
        {
            var error = await Assert.ThrowsAsync<LlmException>(() =>
                renamed.GetRequiredService<IZiarno>().Video("clip").GetVideoAsync(handle, Ct));
            Assert.Contains("could not restore", error.Message, StringComparison.Ordinal);
            Assert.Empty(usage.Records);
        }

        await using var after = Host(omni.Url, original);
        var finished = await after.GetRequiredService<IZiarno>().Video("clip").GetVideoAsync(handle, Ct);

        Assert.Equal(VideoOperationStatus.Completed, finished.Status);
        Assert.Equal(OriginalCost, Assert.Single(usage.Records).Cost);
        Assert.Equal(OriginalCost, tenant.Spent(Payer.Tenant).Today);
    }

    [Fact]
    public async Task Process_without_a_budget_does_not_settle_a_durable_reservation()
    {
        await using var omni = new FaultyProvider(
            FaultyReply.Body(Fixture("omni-text-1-start.json")),
            FaultyReply.Body(Fixture("omni-text-3-completed.json")),
            FaultyReply.Body(Fixture("omni-text-3-completed.json")));
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        using var payer = LlmBudget.For(Payer);
        var handle = await StartAsync(omni, budget);
        using var usage = UsageScope.Begin();

        await using (var worker = Host(omni.Url))
        {
            var error = await Assert.ThrowsAsync<LlmException>(() =>
                worker.GetRequiredService<IZiarno>().Video("clip").GetVideoAsync(handle, Ct));
            Assert.Equal(handle, error.PendingOperationId);
            Assert.Empty(usage.Records);
        }

        await using var configured = Host(omni.Url, budget);
        var finished = await configured.GetRequiredService<IZiarno>().Video("clip").GetVideoAsync(handle, Ct);

        Assert.Equal(VideoOperationStatus.Completed, finished.Status);
        Assert.Equal(OriginalCost, Assert.Single(usage.Records).Cost);
        Assert.Equal(OriginalCost, budget.Spent(Payer.Tenant).Today);
    }

    /// <summary>A handle issued before handles carried the scope, the model and the prices; its durable budget state still belongs to one scope.</summary>
    [Theory]
    [InlineData("case-1", "case-1", true)]
    [InlineData(null, null, true)]
    [InlineData(null, "case-1", true)]
    [InlineData("case-1", "case-2", false)]
    [InlineData("case-1", null, false)]
    public async Task Earlier_handle_is_settled_only_for_the_scope_that_made_the_reservation(string? startedIn, string? collectedIn, bool restored)
    {
        await using var omni = Omni();
        var tenant = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        ILlmBudget Budget() => new CompositeLlmBudget([BudgetTier.PassThrough("tenant", tenant)]);
        string handle;
        using (LlmBudget.For(Payer with { Scope = startedIn }))
        {
            handle = Without(await StartAsync(omni, Budget()), "scp", "prv", "mid", "prc");
        }

        await using var after = Host(omni.Url, Budget());
        using var payer = LlmBudget.For(Payer with { Scope = collectedIn });
        using var usage = UsageScope.Begin();
        var collect = after.GetRequiredService<IZiarno>().Video("clip").GetVideoAsync(handle, Ct);

        if (restored)
        {
            Assert.Equal(VideoOperationStatus.Completed, (await collect).Status);
            Assert.Equal(OriginalCost, Assert.Single(usage.Records).Cost);
            Assert.Equal(OriginalCost, tenant.Spent(Payer.Tenant).Today);
        }
        else
        {
            Assert.Equal(handle, (await Assert.ThrowsAsync<LlmException>(() => collect)).PendingOperationId);
            Assert.Empty(usage.Records);
        }
    }

    [Fact]
    public async Task Generator_disposed_by_one_caller_keeps_working_for_the_others()
    {
        await using var omni = Omni();
        await using var host = Host(omni.Url);
        var ai = host.GetRequiredService<IZiarno>();
        string handle;
        using (var video = ai.Video("clip"))
        {
            handle = (await video.StartVideoAsync(new VideoGenerationRequest("A planet."), cancellationToken: Ct)).OperationId;
        }

        Assert.Equal(VideoOperationStatus.Completed, (await ai.Video("clip").GetVideoAsync(handle, Ct)).Status);
    }

    [Fact]
    public async Task Tasks_share_one_allowance_for_finished_clips()
    {
        // 1 MB in total; each clip has 0.7 MB, so the clip of the second task pushes out the clip of the first one.
        var clip = new byte[700_000];
        "\0\0\0\x18ftypmp42"u8.CopyTo(clip);
        await using var omni = new FaultyProvider(
            FaultyReply.Body(Fixture("omni-text-1-start.json")),
            FaultyReply.Body(Fixture("omni-text-3-completed.json", clip)),
            FaultyReply.Body(Fixture("omni-text-1-start.json")),
            FaultyReply.Body(Fixture("omni-text-3-completed.json", clip)),
            FaultyReply.Body(Fixture("omni-text-3-completed.json", clip)));
        await using var host = Host(omni.Url, configure: o =>
        {
            o.Video.ResultCacheMegabytes = 1;
            o.Video.Tasks["other"] = o.Video.Tasks["clip"];
        });
        var ai = host.GetRequiredService<IZiarno>();
        var first = (await ai.Video("clip").StartVideoAsync(new VideoGenerationRequest("A planet."), cancellationToken: Ct)).OperationId;
        await ai.Video("clip").GetVideoAsync(first, Ct);
        var second = (await ai.Video("other").StartVideoAsync(new VideoGenerationRequest("A planet."), cancellationToken: Ct)).OperationId;
        await ai.Video("other").GetVideoAsync(second, Ct);
        Assert.Equal(4, omni.Connections);

        await ai.Video("other").GetVideoAsync(second, Ct);
        Assert.Equal(4, omni.Connections);
        await ai.Video("clip").GetVideoAsync(first, Ct);
        Assert.Equal(5, omni.Connections);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0.5)]
    [InlineData(4_294_967_295d)]
    public async Task Poll_interval_that_a_timer_cannot_hold_is_refused_before_the_paid_start(double milliseconds)
    {
        await using var omni = Omni();
        await using var host = Host(omni.Url);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => host.GetRequiredService<IZiarno>().Video("clip").GenerateVideoAsync(
            new VideoGenerationRequest("A planet."), new VideoGenerationOptions { PollInterval = TimeSpan.FromMilliseconds(milliseconds) }, cancellationToken: Ct));

        Assert.Equal(0, omni.Connections);
    }

    [Fact]
    public async Task Configured_times_that_a_timer_cannot_hold_stop_startup()
    {
        await using var host = Host("http://127.0.0.1:9/", configure: o =>
        {
            o.Video.PollIntervalSeconds = int.MaxValue;
            o.Video.Tasks["clip"].TimeoutSeconds = int.MaxValue;
        });

        var error = Assert.Throws<OptionsValidationException>(() => host.GetRequiredService<IOptions<ZiarnoOptions>>().Value);

        Assert.Contains(error.Failures, f => f.Contains("Video:PollIntervalSeconds", StringComparison.Ordinal));
        Assert.Contains(error.Failures, f => f.Contains("clip:TimeoutSeconds", StringComparison.Ordinal));
    }

    /// <summary>The handle as an earlier version issued it, without the fields added later.</summary>
    private static string Without(string handle, params string[] added)
    {
        var payload = JsonNode.Parse(Base64Url.DecodeFromChars(handle.AsSpan("zv1:".Length)))!.AsObject();
        foreach (var field in added)
        {
            payload.Remove(field);
        }

        return "zv1:" + Base64Url.EncodeToString(System.Text.Encoding.UTF8.GetBytes(payload.ToJsonString()));
    }

    private static FaultyProvider Omni() =>
        new(FaultyReply.Body(Fixture("omni-text-1-start.json")), FaultyReply.Body(Fixture("omni-text-3-completed.json")));

    private static async Task<string> StartAsync(FaultyProvider omni, ILlmBudget? budget = null)
    {
        await using var before = Host(omni.Url, budget);
        return (await before.GetRequiredService<IZiarno>().Video("clip")
            .StartVideoAsync(new VideoGenerationRequest("A planet."), cancellationToken: Ct)).OperationId;
    }

    private static string Fixture(string fileName, byte[]? mp4 = null) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "video", fileName))
            .Replace(
                "<3412404 znaków base64 — usunięte z nagrania>",
                Convert.ToBase64String(mp4 ?? "\0\0\0\x18ftypmp42\0\0\0\0mp42isom"u8.ToArray()),
                StringComparison.Ordinal);

    private static ServiceProvider Host(string url, ILlmBudget? budget = null, Action<ZiarnoOptions>? configure = null)
    {
        var services = new ServiceCollection();
        if (budget is not null)
        {
            services.AddSingleton(budget);
        }

        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["g"] = new() { Type = "GeminiApi", ApiKey = "test-key", Endpoint = url };
            o.Models["omni"] = new()
            {
                Provider = "g",
                Model = OriginalModel,
                Pricing = new ModelPricing { InputPerMillion = 0.50m, OutputPerMillion = 3.00m, VideoOutputPerMillion = 3.00m },
            };
            o.Video.Tasks["clip"] = new() { Model = "omni", Resolution = "720p", DurationSeconds = 4 };
            configure?.Invoke(o);
        }).AddGoogle();
        return services.BuildServiceProvider();
    }
}
