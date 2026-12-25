using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Ziarno.Budgets;
using Ziarno.Google;
using Ziarno.Testing;
using Ziarno.Video;

namespace Ziarno.Tests;

/// <summary>
/// Money in video generation: a cost incurred at the provider reaches the budget and the records exactly once, and an operation that may
/// have started is neither abandoned nor ordered a second time. The transport of the long-running operation is a local
/// <see cref="FaultyProvider"/>; the operation responses come from the recordings in <c>Fixtures/video</c> (the MP4 bytes are replaced
/// with a minimal header). Veo operation errors (<c>google.rpc.Status</c>) have no recording; only the mapping of the gRPC codes is tested.
/// </summary>
public sealed class VideoSettlementTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] MinimalMp4Bytes = "\0\0\0\x18ftypmp42\0\0\0\0mp42isom"u8.ToArray();

    private static readonly BudgetSubject Payer = new("szkola-gdansk", "nauczyciel-42");

    private static string VideoFixture(string fileName, byte[]? mp4 = null)
    {
        var raw = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "video", fileName));
        var mp4Base64 = Convert.ToBase64String(mp4 ?? MinimalMp4Bytes);
        return raw
            .Replace("<3412404 znaków base64 — usunięte z nagrania>", mp4Base64, StringComparison.Ordinal)
            .Replace("<11334740 znaków base64 — usunięte z nagrania>", mp4Base64, StringComparison.Ordinal);
    }

    private const decimal RecordedCost = 0.0712365m;   // of the recorded usage at OmniPricing

    private static readonly ModelPricing OmniPricing = new() { InputPerMillion = 0.50m, OutputPerMillion = 3.00m, VideoOutputPerMillion = 3.00m };

    private static ServiceProvider Host(
        string omniUrl,
        string? veoUrl = null,
        ILlmBudget? budget = null,
        ILlmUsageSink? sink = null,
        Action<ZiarnoOptions>? configure = null,
        TimeProvider? timeProvider = null)
    {
        var services = new ServiceCollection();
        if (timeProvider is not null)
            services.AddSingleton(timeProvider);

        if (budget is not null)
        {
            services.AddSingleton(budget);
        }

        if (sink is not null)
        {
            services.AddSingleton(sink);
        }

        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["g-omni"] = new ProviderOptions { Type = "GeminiApi", ApiKey = "test-key", Endpoint = omniUrl };
            o.Models["omni"] = new ModelOptions { Provider = "g-omni", Model = "gemini-omni-1.2-flash", Pricing = OmniPricing };
            o.Tasks["default"] = new TaskOptions { Model = "omni" };
            var task = new VideoTaskOptions { Model = "omni", Resolution = "720p", DurationSeconds = 4 };
            if (veoUrl is not null)
            {
                o.Providers["g-veo"] = new ProviderOptions { Type = "GeminiApi", ApiKey = "test-key", Endpoint = veoUrl };
                o.Models["veo-lite"] = new ModelOptions
                {
                    Provider = "g-veo",
                    Model = "veo-3.1-lite-generate-001",
                    Pricing = new ModelPricing { VideoPerSecond = 0.05m },
                };
                task.Fallback = ["veo-lite"];
            }

            o.Video.Tasks["klip"] = task;
            configure?.Invoke(o);
        }).AddGoogle();
        return services.BuildServiceProvider();
    }

    private static VideoGenerationOptions FastPolling => new() { PollInterval = TimeSpan.FromMilliseconds(20) };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Polling_timeout_returns_the_handle_without_failover_or_settling_to_zero(bool pollStarted)
    {
        // The start was accepted. The timeout expires before the first poll or after the first GET is sent.
        var start = FaultyReply.Body(VideoFixture("omni-text-1-start.json"));
        var completed = FaultyReply.Body(VideoFixture("omni-text-3-completed.json"));
        await using var omni = new FaultyProvider(pollStarted ? [start, FaultyReply.Silent(), completed] : [start, completed]);
        await using var veo = new FaultyProvider(FaultyReply.Body(VideoFixture("veo-1-start.json")));
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        var sink = new RecordingSink();
        var clock = new PollDeadlineClock();
        await using var sp = Host(omni.Url, veo.Url, budget, sink,
            o => o.Video.Tasks["klip"].TimeoutSeconds = PollDeadlineClock.TimeoutSeconds, clock);
        var ai = sp.GetRequiredService<IZiarno>();
        using var _ = LlmBudget.For(Payer);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var wait = TimeSpan.FromSeconds(30);
        var pending = ai.Video("klip").GenerateVideoAsync(new VideoGenerationRequest("Fotosynteza w liściu."),
            new() { PollInterval = PollDeadlineClock.Interval }, cancellationToken: lifetime.Token);
        LlmException error;
        try
        {
            var poll = await clock.Poll.Task.WaitAsync(wait, Ct);
            if (pollStarted)
            {
                Assert.True(poll.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan));
                await omni.WaitForRequestsAsync(2, wait, Ct);
            }

            var deadline = await clock.Deadline.Task.WaitAsync(wait, Ct);
            Assert.True(deadline.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan));
            error = await Assert.ThrowsAsync<LlmException>(() => pending.WaitAsync(wait, Ct));
        }
        finally { lifetime.Cancel(); }

        Assert.Equal(LlmErrorKind.Timeout, error.Kind);
        Assert.StartsWith("zv1:", error.PendingOperationId, StringComparison.Ordinal);
        Assert.Equal(pollStarted ? 2 : 1, omni.Requests.Count);
        Assert.Equal(0, veo.Connections);                                  // no second order from the fallback model
        Assert.Empty(sink.Records);                                        // neither an error record nor a zero
        var reserved = budget.Spent(Payer.Tenant).Today;
        Assert.True(reserved > 0.05m, $"reservation released: {reserved}");  // the estimate still counts against the limit

        var done = await ai.Video("klip").GetVideoAsync(error.PendingOperationId!, Ct);

        Assert.Equal(VideoOperationStatus.Completed, done.Status);
        Assert.Equal(0.0712365m, done.Result!.Cost);
        Assert.Equal(0.0712365m, budget.Spent(Payer.Tenant).Today);       // the actual cost instead of the estimate
        var record = Assert.Single(sink.Records);
        Assert.True(record.Success);
    }

    [Fact]
    public async Task Permanent_polling_error_returns_the_handle_without_failover()
    {
        await using var omni = new FaultyProvider(
            FaultyReply.Body(VideoFixture("omni-text-1-start.json")),
            FaultyReply.Status(403, """{"error":{"code":403,"message":"Permission denied on interaction","status":"PERMISSION_DENIED"}}"""));
        await using var veo = new FaultyProvider(FaultyReply.Body(VideoFixture("veo-1-start.json")));
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        var sink = new RecordingSink();
        await using var sp = Host(omni.Url, veo.Url, budget, sink);
        using var _ = LlmBudget.For(Payer);

        var error = await Assert.ThrowsAsync<LlmException>(() =>
            sp.GetRequiredService<IZiarno>().Video("klip").GenerateVideoAsync(new VideoGenerationRequest("Ruch planet."), FastPolling, cancellationToken: Ct));

        Assert.Equal(LlmErrorKind.Unauthorized, error.Kind);
        Assert.NotNull(error.PendingOperationId);
        Assert.Equal(0, veo.Connections);
        Assert.Empty(sink.Records);
        Assert.True(budget.Spent(Payer.Tenant).Today > 0m);
    }

    [Fact]
    public async Task Transient_polling_error_is_retried_within_the_timeout()
    {
        await using var omni = new FaultyProvider(
            FaultyReply.Body(VideoFixture("omni-text-1-start.json")),
            FaultyReply.Status(503, """{"error":{"code":503,"message":"Model overloaded","status":"UNAVAILABLE"}}"""),
            FaultyReply.Drop(),
            FaultyReply.Body(VideoFixture("omni-text-3-completed.json")));
        var sink = new RecordingSink();
        await using var sp = Host(omni.Url, sink: sink);

        var result = await sp.GetRequiredService<IZiarno>().Video("klip")
            .GenerateVideoAsync(new VideoGenerationRequest("Ruch planet."), FastPolling, cancellationToken: Ct);

        Assert.Equal("omni", result.ModelAlias);
        Assert.Equal(4, omni.Connections);
        Assert.True(Assert.Single(sink.Records).Success);
    }

    [Fact]
    public async Task Uncertain_start_is_not_retried_or_failed_over_and_the_reservation_stays()
    {
        // Connection dropped after the start was sent: the provider may have accepted the request (a billable clip) and the handle is unknown.
        await using var omni = new FaultyProvider(FaultyReply.Drop(), FaultyReply.Body(VideoFixture("omni-text-1-start.json")));
        await using var veo = new FaultyProvider(FaultyReply.Body(VideoFixture("veo-1-start.json")));
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        var sink = new RecordingSink();
        await using var sp = Host(omni.Url, veo.Url, budget, sink, o => o.Retry.MaxRetries = 3);
        using var _ = LlmBudget.For(Payer);

        var error = await Assert.ThrowsAsync<LlmException>(() =>
            sp.GetRequiredService<IZiarno>().Video("klip").GenerateVideoAsync(new VideoGenerationRequest("Wahadło."), FastPolling, cancellationToken: Ct));

        Assert.Contains("does not know", error.Message, StringComparison.Ordinal);
        Assert.Null(error.PendingOperationId);
        Assert.Equal(1, omni.Connections);                                 // the start is not retried
        Assert.Equal(0, veo.Connections);                                  // no fallback model
        Assert.True(budget.Spent(Payer.Tenant).Today > 0m);               // the reservation stays until it expires
        Assert.False(Assert.Single(sink.Records).Success);
    }

    [Fact]
    public async Task Gateway_502_at_start_is_uncertain()
    {
        await using var omni = new FaultyProvider(FaultyReply.Status(502, """{"error":{"code":502,"message":"Bad Gateway"}}"""));
        await using var veo = new FaultyProvider(FaultyReply.Body(VideoFixture("veo-1-start.json")));
        await using var sp = Host(omni.Url, veo.Url, configure: o => o.Retry.MaxRetries = 3);

        var error = await Assert.ThrowsAsync<LlmException>(() =>
            sp.GetRequiredService<IZiarno>().Video("klip").StartVideoAsync(new VideoGenerationRequest("Wahadło."), cancellationToken: Ct));

        Assert.Equal(502, error.StatusCode);
        Assert.Contains("does not know", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, omni.Connections);
        Assert.Equal(0, veo.Connections);
    }

    [Fact]
    public async Task Certain_503_refusal_of_the_start_is_retried_and_then_goes_to_the_fallback_model()
    {
        const string overloaded = """{"error":{"code":503,"message":"Model overloaded","status":"UNAVAILABLE"}}""";
        await using var omni = new FaultyProvider(FaultyReply.Status(503, overloaded), FaultyReply.Status(503, overloaded));
        await using var veo = new FaultyProvider(
            FaultyReply.Body(VideoFixture("veo-1-start.json")),
            FaultyReply.Body(VideoFixture("veo-3-done.json")));
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        var sink = new RecordingSink();
        await using var sp = Host(omni.Url, veo.Url, budget, sink, o =>
        {
            o.Retry.MaxRetries = 1;
            o.Retry.BaseDelayMs = 1;
        });
        using var _ = LlmBudget.For(Payer);

        var result = await sp.GetRequiredService<IZiarno>().Video("klip")
            .GenerateVideoAsync(new VideoGenerationRequest("Wahadło."), FastPolling, cancellationToken: Ct);

        Assert.Equal("veo-lite", result.ModelAlias);
        Assert.Equal(2, omni.Connections);                                 // one retry of a certain refusal
        Assert.Equal(0.20m, budget.Spent(Payer.Tenant).Today);            // the refusal is settled to 0, the Veo clip costs 4 s × 0.05
        Assert.Equal([false, true], sink.Records.Select(r => r.Success).ToArray());
    }

    [Fact]
    public async Task Timeout_in_the_pause_before_retrying_a_certain_refusal_allows_the_fallback_model()
    {
        // 429 with Retry-After 5 s: a deterministic clock fires the first model's timeout exactly in the pause before the retry
        // (when no start request is in flight), which leaves the fallback model the full 37 s budget.
        var retryDelay = TimeSpan.FromSeconds(5);
        var clock = new PollDeadlineClock(pollInterval: retryDelay);
        await using var omni = new FaultyProvider(FaultyReply.RateLimited(retryDelay));
        await using var veo = new FaultyProvider(
            FaultyReply.Body(VideoFixture("veo-1-start.json")),
            FaultyReply.Body(VideoFixture("veo-3-done.json")));
        await using var sp = Host(omni.Url, veo.Url, configure: o =>
        {
            o.Retry.MaxRetries = 2;
            o.Video.Tasks["klip"].TimeoutSeconds = PollDeadlineClock.TimeoutSeconds;
        }, timeProvider: clock);

        var run = sp.GetRequiredService<IZiarno>().Video("klip")
            .GenerateVideoAsync(new VideoGenerationRequest("Wahadło."), FastPolling, cancellationToken: Ct);

        // Wait until the first model enters the Retry-After pause, then expire its timeout.
        await clock.Poll.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var deadline = await clock.Deadline.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        deadline.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);

        var result = await run;

        Assert.Equal("veo-lite", result.ModelAlias);
        Assert.Equal(1, omni.Connections);
    }

    [Fact]
    public async Task Connection_failure_before_the_start_is_sent_is_retried()
    {
        // Reserve a TCP socket with Bind and no Listen and keep it open until the end of the test:
        // the port does not return to the ephemeral pool (no collision with parallel FaultyProvider tests),
        // and every connection attempt gets an immediate RST (ConnectionRefused).
        using var closedSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        closedSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var closedPort = ((IPEndPoint)closedSocket.LocalEndPoint!).Port;

        await using var veo = new FaultyProvider(
            FaultyReply.Body(VideoFixture("veo-1-start.json")),
            FaultyReply.Body(VideoFixture("veo-3-done.json")));
        await using var sp = Host($"http://127.0.0.1:{closedPort}/", veo.Url, configure: o =>
        {
            o.Retry.MaxRetries = 1;
            o.Retry.BaseDelayMs = 1;
        });

        var result = await sp.GetRequiredService<IZiarno>().Video("klip")
            .GenerateVideoAsync(new VideoGenerationRequest("Wahadło."), FastPolling, cancellationToken: Ct);

        Assert.Equal("veo-lite", result.ModelAlias);                       // the start certainly did not arrive, so the fallback model is allowed
    }

    [Fact]
    public async Task Caller_cancellation_asks_the_provider_to_cancel_Omni()
    {
        await using var omni = new FaultyProvider(
            FaultyReply.Body(VideoFixture("omni-text-1-start.json")),
            FaultyReply.Body(VideoFixture("omni-text-2-in-progress.json")));
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        await using var sp = Host(omni.Url, budget: budget);
        using var _ = LlmBudget.For(Payer);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        string? handle = null;
        var progress = new SyncProgress(op =>
        {
            if (handle is null)
            {
                handle = op.OperationId;
                cts.CancelAfter(TimeSpan.FromMilliseconds(100));   // once; later progress reports do not postpone the cancellation
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sp.GetRequiredService<IZiarno>().Video("klip").GenerateVideoAsync(new VideoGenerationRequest("Ruch planet."), FastPolling, progress, cts.Token));

        var cancel = Assert.Single(omni.Requests, r => r.Path.EndsWith("/cancel", StringComparison.Ordinal));
        Assert.Equal("POST", cancel.Method);
        Assert.Contains("ChBjOGFiOGM5Y2I4MDAyZTM2EAgaAmYwKgRtYWlu", cancel.Path, StringComparison.Ordinal);
        Assert.StartsWith("zv1:", handle, StringComparison.Ordinal);
        Assert.True(budget.Spent(Payer.Tenant).Today > 0m);               // the reservation stays because the operation may have completed
    }

    [Fact]
    public async Task Collecting_a_handle_requires_the_same_payer()
    {
        await using var omni = new FaultyProvider(
            FaultyReply.Body(VideoFixture("omni-text-1-start.json")),
            FaultyReply.Body(VideoFixture("omni-text-3-completed.json")));
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        await using var sp = Host(omni.Url, budget: budget);
        var video = sp.GetRequiredService<IZiarno>().Video("klip");
        string handle;
        using (LlmBudget.For(Payer))
        {
            handle = (await video.StartVideoAsync(new VideoGenerationRequest("Ruch planet."), cancellationToken: Ct)).OperationId;
        }

        using (LlmBudget.For(new BudgetSubject("inna-szkola", "nauczyciel-42")))
        {
            var other = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => video.GetVideoAsync(handle, Ct));
            Assert.Contains("szkola-gdansk/nauczyciel-42", other.Message, StringComparison.Ordinal);
            Assert.Contains("is not signed", other.Message, StringComparison.Ordinal);
        }

        using (LlmBudget.For(new BudgetSubject("szkola-gdansk", "uczen-1")))
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => video.GetVideoAsync(handle, Ct));
        }

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => video.GetVideoAsync(handle, Ct));   // no payer
        Assert.Equal(1, omni.Connections);                                 // refused before the provider is queried

        using (LlmBudget.For(Payer))
        {
            Assert.Equal(VideoOperationStatus.Completed, (await video.GetVideoAsync(handle, Ct)).Status);
        }
    }

    /// <summary>The budget state is tied to the payer together with the scope. Without the scope only the reserved estimate would remain after a restart, and the cost would disappear when it expired.</summary>
    [Fact]
    public async Task Clip_collected_after_a_restart_is_charged_to_the_tenant_and_scope_budgets()
    {
        await using var omni = new FaultyProvider(
            FaultyReply.Body(VideoFixture("omni-text-1-start.json")),
            FaultyReply.Body(VideoFixture("omni-text-3-completed.json")));
        InMemoryLlmBudget tenant = new(new BudgetLimits(TenantDaily: 5m)), matter = new(new BudgetLimits(TenantDaily: 5m));
        ILlmBudget Budget() => new CompositeLlmBudget([BudgetTier.PassThrough("tenant", tenant), BudgetTier.ForScope("case", matter, requireScope: true)]);
        string handle;
        await using (var before = Host(omni.Url, budget: Budget()))
        using (LlmBudget.For(Payer with { Scope = "case-77" }))
        {
            handle = (await before.GetRequiredService<IZiarno>().Video("klip").StartVideoAsync(new VideoGenerationRequest("Ruch planet."), cancellationToken: Ct)).OperationId;
        }

        var estimate = tenant.Spent(Payer.Tenant).Today;
        var sink = new RecordingSink();
        await using var after = Host(omni.Url, budget: Budget(), sink: sink);
        using (LlmBudget.For(Payer))   // background collection knows the tenant and the user; the handle carries the scope
        {
            var finished = await after.GetRequiredService<IZiarno>().Video("klip").GetVideoAsync(handle, Ct);
            Assert.Equal(VideoOperationStatus.Completed, finished.Status);
        }

        var cost = Assert.Single(sink.Records).Cost ?? 0m;
        Assert.True(cost > 0m);
        Assert.NotEqual(estimate, cost);   // otherwise the test could not tell a settlement from a reservation left in place
        Assert.Equal(cost, tenant.Spent(Payer.Tenant).Today);
        Assert.Equal(cost, matter.Spent(BudgetTier.EncodeScopeTenant(Payer.Tenant, "case-77")).Today);
    }

    /// <summary>When the budget store times out, the caller keeps the handle to the completed clip.</summary>
    [Fact]
    public async Task An_interrupted_settlement_preserves_the_completed_clip_handle()
    {
        var completed = FaultyReply.Body(VideoFixture("omni-text-3-completed.json"));
        await using var omni = new FaultyProvider(completed, completed);
        await using var veo = new FaultyProvider(FaultyReply.Body(VideoFixture("veo-1-start.json")));
        var spent = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        var budget = new CancelledSettlementBudget(spent);
        await using var sp = Host(omni.Url, veo.Url, budget);
        using var _ = LlmBudget.For(Payer);
        var video = sp.GetRequiredService<IZiarno>().Video("klip");

        var error = await Assert.ThrowsAsync<LlmException>(() => video.GenerateVideoAsync(new VideoGenerationRequest("Ruch planet."), FastPolling, cancellationToken: Ct));

        Assert.Equal(0, veo.Connections);
        budget.Cancelled = false;
        var clip = await video.GetVideoAsync(error.PendingOperationId!, Ct);
        Assert.Equal(VideoOperationStatus.Completed, clip.Status);
        Assert.Equal(RecordedCost, spent.Spent(Payer.Tenant).Today);
    }

    /// <summary>A clip resumed without durable reservations is charged once and is retained even on refusal.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resuming_a_clip_charges_a_budget_without_durable_reservations(bool refuses)
    {
        await using var omni = new FaultyProvider(
            FaultyReply.Body(VideoFixture("omni-text-1-start.json")),
            FaultyReply.Body(VideoFixture("omni-text-3-completed.json")));
        using var _ = LlmBudget.For(Payer);
        string handle;
        await using (var before = Host(omni.Url, budget: new PlainBudget()))
        {
            handle = (await before.GetRequiredService<IZiarno>().Video("klip").StartVideoAsync(new VideoGenerationRequest("Ruch planet."), cancellationToken: Ct)).OperationId;
        }

        var budget = new PlainBudget { Refuses = refuses };
        var sink = new RecordingSink();
        await using var after = Host(omni.Url, budget: budget, sink: sink);
        var video = after.GetRequiredService<IZiarno>().Video("klip");
        Assert.Equal(VideoOperationStatus.Completed, (await video.GetVideoAsync(handle, Ct)).Status);
        await video.GetVideoAsync(handle, Ct);

        Assert.Equal(RecordedCost, Assert.Single(sink.Records).Cost);
        var request = Assert.Single(budget.Requests);
        Assert.Equal((Payer, 0m, true), (request.Subject, request.EstimatedCost, request.AlreadyIncurred));
        Assert.Equal(refuses ? [] : [RecordedCost], budget.Settled);
    }

    [Fact]
    public async Task Same_handle_in_two_instances_with_one_budget_is_settled_once()
    {
        await using var omni = new FaultyProvider(
            FaultyReply.Body(VideoFixture("omni-text-1-start.json")),
            FaultyReply.Body(VideoFixture("omni-text-3-completed.json")));
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        var sink = new RecordingSink();
        await using var host1 = Host(omni.Url, budget: budget, sink: sink);
        await using var host2 = Host(omni.Url, budget: budget, sink: sink);
        using var _ = LlmBudget.For(Payer);

        var handle = (await host1.GetRequiredService<IZiarno>().Video("klip")
            .StartVideoAsync(new VideoGenerationRequest("Ruch planet."), cancellationToken: Ct)).OperationId;
        var first = await host1.GetRequiredService<IZiarno>().Video("klip").GetVideoAsync(handle, Ct);
        var second = await host2.GetRequiredService<IZiarno>().Video("klip").GetVideoAsync(handle, Ct);

        Assert.Equal(VideoOperationStatus.Completed, first.Status);
        Assert.Equal(VideoOperationStatus.Completed, second.Status);       // the second collection gets the clip…
        Assert.Equal(MinimalMp4Bytes, second.Result!.PrimaryVideo.Data.ToArray());
        Assert.Single(sink.Records);                                       // …but no second record
        Assert.Equal(0.0712365m, budget.Spent(Payer.Tenant).Today);       // and no second charge
    }

    /// <summary>The sink of the first operation collects the second one and the first one again, through the same generator.</summary>
    [Fact]
    public async Task Usage_sink_can_collect_operations_of_the_generator_that_reports_to_it()
    {
        await using var omni = new FaultyProvider(
            FaultyReply.Body(VideoFixture("omni-text-1-start.json")),
            FaultyReply.Body(VideoFixture("omni-text-1-start.json")),
            FaultyReply.Body(VideoFixture("omni-text-3-completed.json")));
        IZiarnoVideoGenerator? video = null;
        string first = "", second = "";
        List<VideoOperation> collected = [];
        var sink = new CallbackSink(async record =>
        {
            if (collected.Count == 0)
            {
                collected.Add(await video!.GetVideoAsync(first, Ct));
                collected.Add(await video.GetVideoAsync(second, Ct));
            }
        });
        await using var sp = Host(omni.Url, sink: sink);
        video = sp.GetRequiredService<IZiarno>().Video("klip");
        first = (await video.StartVideoAsync(new VideoGenerationRequest("Ruch planet."), cancellationToken: Ct)).OperationId;
        second = (await video.StartVideoAsync(
            new VideoGenerationRequest("Ruch planet."), new VideoGenerationOptions { DurationSeconds = 5 }, Ct)).OperationId;

        var finished = await video.GetVideoAsync(first, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Same(finished, collected[0]);                               // settled before the report, so it is not collected again
        Assert.Equal(VideoOperationStatus.Completed, collected[1].Status);
        Assert.Equal(2, sink.Records.Count);                               // one record of each operation
    }

    /// <summary>A budget notification comes from inside the settlement and may collect another operation.</summary>
    [Fact]
    public async Task Budget_notification_can_collect_another_operation_of_the_same_generator()
    {
        await using var omni = new FaultyProvider(
            FaultyReply.Body(VideoFixture("omni-text-1-start.json")),
            FaultyReply.Body(VideoFixture("omni-text-1-start.json")),
            FaultyReply.Body(VideoFixture("omni-text-3-completed.json")));
        IZiarnoVideoGenerator? video = null;
        var second = "";
        VideoOperation? collected = null;
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 1m))
        {
            ThresholdAlerts = new BudgetThresholdOptions
            {
                Thresholds = [0.05m],
                OnThresholdCrossed = async (_, _) => collected ??= await video!.GetVideoAsync(second, Ct),
            },
        };
        var sink = new RecordingSink();
        await using var sp = Host(omni.Url, budget: budget, sink: sink);
        using var _ = LlmBudget.For(Payer);
        video = sp.GetRequiredService<IZiarno>().Video("klip");
        var first = (await video.StartVideoAsync(new VideoGenerationRequest("Ruch planet."), cancellationToken: Ct)).OperationId;
        second = (await video.StartVideoAsync(
            new VideoGenerationRequest("Ruch planet."), new VideoGenerationOptions { DurationSeconds = 5 }, Ct)).OperationId;

        await video.GetVideoAsync(first, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Equal(VideoOperationStatus.Completed, collected?.Status);
        Assert.Equal(2, sink.Records.Count);
        Assert.Equal(2 * RecordedCost, budget.Spent(Payer.Tenant).Today);
    }

    /// <summary>
    /// Two settlements whose budget notifications collect each other's video would wait for each other for good. The nested collection is refused,
    /// both videos are settled, and the refused one can be collected afterwards.
    /// </summary>
    [Fact]
    public async Task Budget_notifications_that_collect_each_others_video_do_not_block()
    {
        await using var omni = new FaultyProvider(
            FaultyReply.Body(VideoFixture("omni-text-1-start.json")),
            FaultyReply.Body(VideoFixture("omni-text-1-start.json")),
            FaultyReply.Body(VideoFixture("omni-text-3-completed.json")));
        IZiarnoVideoGenerator? video = null;
        var operations = new Dictionary<string, string>();
        var refused = new ConcurrentQueue<Exception>();
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 1m))
        {
            ThresholdAlerts = new BudgetThresholdOptions
            {
                Thresholds = [0.05m],
                OnThresholdCrossed = async (crossing, cancellationToken) =>
                {
                    if (Interlocked.Increment(ref arrived) == 2) both.TrySetResult();
                    await both.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
                    try
                    {
                        var other = crossing.Subject.Tenant == "a" ? "b" : "a";
                        using var _ = LlmBudget.For(new(other));
                        await video!.GetVideoAsync(operations[other], Ct);
                    }
                    catch (Exception ex)
                    {
                        refused.Enqueue(ex);
                    }
                },
            },
        };
        var sink = new RecordingSink();
        await using var sp = Host(omni.Url, budget: budget, sink: sink);
        video = sp.GetRequiredService<IZiarno>().Video("klip");
        foreach (var tenant in new[] { "a", "b" })
        {
            using var _ = LlmBudget.For(new(tenant));
            operations[tenant] = (await video.StartVideoAsync(
                new VideoGenerationRequest("Ruch planet."), new VideoGenerationOptions { DurationSeconds = tenant == "a" ? 4 : 5 }, Ct)).OperationId;
        }

        var results = await Task.WhenAll(operations.Select(async o =>
        {
            using var _ = LlmBudget.For(new(o.Key));
            return await video.GetVideoAsync(o.Value, Ct);
        })).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.All(results, r => Assert.Equal(VideoOperationStatus.Completed, r.Status));
        Assert.All(refused, ex => Assert.Contains("being settled right now", Assert.IsType<InvalidOperationException>(ex).Message, StringComparison.Ordinal));
        Assert.NotEmpty(refused);
        Assert.Equal(2, sink.Records.Count);
        Assert.Equal((RecordedCost, RecordedCost), (budget.Spent("a").Today, budget.Spent("b").Today));
    }

    /// <summary>The settlement of the first video is still open when the record of the second one, collected inside it, asks for the first again.</summary>
    [Fact]
    public async Task Record_of_a_nested_collection_does_not_wait_for_the_settlement_around_it()
    {
        await using var omni = new FaultyProvider(
            FaultyReply.Body(VideoFixture("omni-text-1-start.json")),
            FaultyReply.Body(VideoFixture("omni-text-1-start.json")),
            FaultyReply.Body(VideoFixture("omni-text-3-completed.json")));
        IZiarnoVideoGenerator? video = null;
        string first = "", second = "";
        VideoOperation? nested = null;
        Exception? refused = null;
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 1m))
        {
            ThresholdAlerts = new BudgetThresholdOptions
            {
                Thresholds = [0.05m],
                OnThresholdCrossed = async (_, _) => nested ??= await video!.GetVideoAsync(second, Ct),
            },
        };
        var sink = new CallbackSink(async _ =>
        {
            if (nested is null && refused is null) refused = await Record.ExceptionAsync(() => video!.GetVideoAsync(first, Ct));
        });
        await using var sp = Host(omni.Url, budget: budget, sink: sink);
        using var _ = LlmBudget.For(Payer);
        video = sp.GetRequiredService<IZiarno>().Video("klip");
        first = (await video.StartVideoAsync(new VideoGenerationRequest("Ruch planet."), cancellationToken: Ct)).OperationId;
        second = (await video.StartVideoAsync(
            new VideoGenerationRequest("Ruch planet."), new VideoGenerationOptions { DurationSeconds = 5 }, Ct)).OperationId;

        await video.GetVideoAsync(first, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(VideoOperationStatus.Completed, nested?.Status);
        Assert.Contains("being settled right now", Assert.IsType<InvalidOperationException>(refused).Message, StringComparison.Ordinal);
        Assert.Equal(2, sink.Records.Count);
        Assert.Equal(2 * RecordedCost, budget.Spent(Payer.Tenant).Today);
    }

    [Fact]
    public async Task Concurrent_collections_of_one_operation_write_one_record()
    {
        await using var omni = new FaultyProvider(
            FaultyReply.Body(VideoFixture("omni-text-1-start.json")),
            FaultyReply.Body(VideoFixture("omni-text-3-completed.json")));
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        var reporting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new CallbackSink(async _ =>
        {
            reporting.TrySetResult();
            await release.Task;
        });
        await using var sp = Host(omni.Url, budget: budget, sink: sink);
        using var _ = LlmBudget.For(Payer);
        var video = sp.GetRequiredService<IZiarno>().Video("klip");
        var handle = (await video.StartVideoAsync(new VideoGenerationRequest("Ruch planet."), cancellationToken: Ct)).OperationId;

        var first = video.GetVideoAsync(handle, Ct);
        await reporting.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        VideoOperation second;
        try
        {
            // The first caller has settled the operation and is still writing the record: the clip is there for the others.
            second = await video.GetVideoAsync(handle, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        }
        finally
        {
            release.SetResult();
        }

        Assert.Same(second, await first);
        Assert.Single(sink.Records);
        Assert.Equal(RecordedCost, budget.Spent(Payer.Tenant).Today);
    }

    /// <summary>The recorded response with its usage and the content changed: no clip, unreadable bytes, or a terminal status other than completed.</summary>
    [Theory]
    [InlineData("no clip", false)]
    [InlineData("no clip", true)]
    [InlineData("unreadable clip", false)]
    [InlineData("unreadable clip", true)]
    [InlineData("failed", false)]
    [InlineData("cancelled", false)]
    public async Task Usage_reported_with_a_failed_video_is_charged_once(string outcome, bool finishedAtStart)
    {
        var response = JsonNode.Parse(VideoFixture("omni-text-3-completed.json"))!;
        switch (outcome)
        {
            case "no clip":
                response["steps"] = new JsonArray();
                break;
            case "unreadable clip":
                response["steps"]!.AsArray()[^1]!["content"]![0]!["data"] = "not base64!";
                break;
            default:
                response["status"] = outcome;
                response["steps"] = new JsonArray();
                break;
        }

        var finished = FaultyReply.Body(response.ToJsonString());
        await using var omni = new FaultyProvider(
            finishedAtStart ? [finished, finished] : [FaultyReply.Body(VideoFixture("omni-text-1-start.json")), finished]);
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        var sink = new RecordingSink();
        await using var sp = Host(omni.Url, budget: budget, sink: sink);
        using var _ = LlmBudget.For(Payer);
        var video = sp.GetRequiredService<IZiarno>().Video("klip");

        var handle = (await video.StartVideoAsync(new VideoGenerationRequest("Ruch planet."), cancellationToken: Ct)).OperationId;
        var operation = await video.GetVideoAsync(handle, Ct);
        await video.GetVideoAsync(handle, Ct);

        Assert.Equal(VideoOperationStatus.Failed, operation.Status);
        var record = Assert.Single(sink.Records);
        Assert.Equal(operation.ErrorKind, record.Error);
        Assert.Equal(93, record.InputTokens);
        Assert.Equal((0L, 0L), (record.Videos, record.VideoDurationMs));   // no clip was supplied
        Assert.Equal(RecordedCost, record.Cost);
        Assert.Equal(RecordedCost, budget.Spent(Payer.Tenant).Today);
    }

    [Fact]
    public async Task Failed_video_without_reported_usage_has_no_cost()
    {
        var response = JsonNode.Parse(VideoFixture("omni-text-3-completed.json"))!.AsObject();
        response["steps"] = new JsonArray();
        response.Remove("usage");
        await using var omni = new FaultyProvider(
            FaultyReply.Body(VideoFixture("omni-text-1-start.json")), FaultyReply.Body(response.ToJsonString()));
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        var sink = new RecordingSink();
        await using var sp = Host(omni.Url, budget: budget, sink: sink);
        using var _ = LlmBudget.For(Payer);
        var video = sp.GetRequiredService<IZiarno>().Video("klip");

        var handle = (await video.StartVideoAsync(new VideoGenerationRequest("Ruch planet."), cancellationToken: Ct)).OperationId;
        Assert.Equal(VideoOperationStatus.Failed, (await video.GetVideoAsync(handle, Ct)).Status);

        Assert.Null(Assert.Single(sink.Records).Cost);
        Assert.Equal(0m, budget.Spent(Payer.Tenant).Today);
    }

    /// <summary>The start happens before an announced price change, and the finished clip comes back after it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Clip_costs_the_price_from_the_start_also_when_it_is_ready_at_once(bool finishedAtStart)
    {
        var completed = FaultyReply.Body(VideoFixture("omni-text-3-completed.json"));
        await using var omni = new FaultyProvider(
            finishedAtStart ? [completed] : [FaultyReply.Body(VideoFixture("omni-text-1-start.json")), completed]);
        var sink = new RecordingSink();
        var clock = new FixedTime(DateTimeOffset.UtcNow.AddDays(-2));
        await using var sp = Host(omni.Url, sink: sink, timeProvider: clock, configure: o => o.Models["omni"].Pricing = new ModelPricing
        {
            InputPerMillion = 0.50m,
            OutputPerMillion = 3.00m,
            VideoOutputPerMillion = 3.00m,
            Changes = [new() { EffectiveFrom = DateTimeOffset.UtcNow.AddDays(-1), InputPerMillion = 5m, OutputPerMillion = 30m, VideoOutputPerMillion = 30m }],
        });
        var video = sp.GetRequiredService<IZiarno>().Video("klip");

        var handle = (await video.StartVideoAsync(new VideoGenerationRequest("Ruch planet."), cancellationToken: Ct)).OperationId;
        var operation = await video.GetVideoAsync(handle, Ct);

        Assert.Equal(VideoOperationStatus.Completed, operation.Status);
        Assert.Equal(RecordedCost, operation.Result!.Cost);
        Assert.Equal(RecordedCost, Assert.Single(sink.Records).Cost);
    }

    [Fact]
    public async Task Missing_rate_for_a_resolution_set_in_code_is_an_error_before_the_billable_operation()
    {
        await using var veo = new FaultyProvider(FaultyReply.Body(VideoFixture("veo-1-start.json")));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["g"] = new ProviderOptions { Type = "GeminiApi", ApiKey = "test-key", Endpoint = veo.Url };
            o.Models["veo"] = new ModelOptions
            {
                Provider = "g",
                Model = "veo-3.1-fast-generate-001",
                Pricing = new ModelPricing { VideoPerSecondByResolution = new() { ["720p"] = 0.10m } },
            };
            o.Models["veo-free"] = new ModelOptions
            {
                Provider = "g",
                Model = "veo-3.1-lite-generate-001",
                Pricing = new ModelPricing { VideoPerSecond = 0m, VideoWithAudioPerSecond = 0m },   // an explicit 0 is allowed
            };
            o.Tasks["default"] = new TaskOptions { Model = "veo" };
            o.Video.Tasks["klip"] = new VideoTaskOptions { Model = "veo", Resolution = "720p", DurationSeconds = 4, Audio = false };
            o.Video.Tasks["darmowy"] = new VideoTaskOptions { Model = "veo-free", Resolution = "1080p", DurationSeconds = 4, Audio = true };
        }).AddGoogle();
        await using var sp = services.BuildServiceProvider();
        var ai = sp.GetRequiredService<IZiarno>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ai.Video("klip").StartVideoAsync(new VideoGenerationRequest("Wahadło."), new VideoGenerationOptions { Resolution = "1080p" }, Ct));

        Assert.Contains("1080p", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, veo.Connections);

        var free = await ai.Video("darmowy").StartVideoAsync(new VideoGenerationRequest("Wahadło."), cancellationToken: Ct);
        Assert.Equal(VideoOperationStatus.InProgress, free.Status);
    }

    [Theory]
    [InlineData("gemini-3.8-flash", "720p", null, "does not support video generation with this model")]
    [InlineData("veo-3.1-fast-generate-001", "1080p", null, "has no rate for resolution '1080p'")]
    [InlineData("veo-3.1-fast-generate-001", "720p", 3600, "the budget reservation would expire")]
    public void Video_task_is_validated_at_startup(string model, string resolution, int? timeoutSeconds, string expected)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["g"] = new ProviderOptions { Type = "GeminiApi", ApiKey = "test-key" };
            o.Models["m"] = new ModelOptions
            {
                Provider = "g",
                Model = model,
                Pricing = new ModelPricing { VideoPerSecondByResolution = new() { ["720p"] = 0.10m } },
            };
            o.Tasks["default"] = new TaskOptions { Model = "m" };
            o.Video.Tasks["klip"] = new VideoTaskOptions { Model = "m", Resolution = resolution, DurationSeconds = 4, TimeoutSeconds = timeoutSeconds };
        }).AddGoogle();
        using var sp = services.BuildServiceProvider();

        var error = Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IZiarno>());

        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Response_with_a_clip_over_the_size_limit_is_a_readable_error()
    {
        var bigClip = new byte[(int)(1.5 * 1024 * 1024)];
        MinimalMp4Bytes.CopyTo(bigClip, 0);
        await using var omni = new FaultyProvider(
            FaultyReply.Body(VideoFixture("omni-text-1-start.json")),
            FaultyReply.Body(VideoFixture("omni-text-3-completed.json", bigClip)));
        await using var sp = Host(omni.Url, configure: o => o.Providers["g-omni"].Settings["VideoMaxResponseMegabytes"] = "1");
        var video = sp.GetRequiredService<IZiarno>().Video("klip");

        var started = await video.StartVideoAsync(new VideoGenerationRequest("Ruch planet."), cancellationToken: Ct);
        var error = await Assert.ThrowsAsync<LlmException>(() => video.GetVideoAsync(started.OperationId, Ct));

        Assert.Equal(LlmErrorKind.InvalidRequest, error.Kind);
        Assert.Contains("VideoMaxResponseMegabytes", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(3, "The prompt could not be submitted. This prompt contains sensitive words that violate Google's Responsible AI practices.", LlmErrorKind.ContentFiltered)]
    [InlineData(3, "Invalid resolution for this model.", LlmErrorKind.InvalidRequest)]
    [InlineData(4, "Deadline exceeded.", LlmErrorKind.Timeout)]
    [InlineData(7, "Permission denied.", LlmErrorKind.Unauthorized)]
    [InlineData(16, "Request had invalid authentication credentials.", LlmErrorKind.Unauthorized)]
    [InlineData(8, "Resource exhausted.", LlmErrorKind.RateLimited)]
    [InlineData(13, "Internal error.", LlmErrorKind.ServerError)]
    [InlineData(14, "The service is currently unavailable.", LlmErrorKind.Unavailable)]
    [InlineData(1, "Operation cancelled.", LlmErrorKind.Unavailable)]
    public void GRPC_code_of_a_Veo_operation_error_is_mapped_to_an_error_kind(int code, string message, LlmErrorKind expected)
    {
        var status = new JsonObject { ["code"] = code, ["message"] = message };

        var error = GoogleErrors.FromOperationStatus(status, "g", "veo-3.1-lite-generate-001");

        Assert.Equal(expected, error.Kind);
        Assert.Null(error.StatusCode);                                    // this is not an HTTP status
        Assert.NotNull(error.ProviderCode);
    }

    [Fact]
    public void Exhausted_daily_limit_in_a_Veo_operation_is_QuotaExhausted_with_a_reset_time()
    {
        var status = JsonNode.Parse("""
            {"code":8,"message":"Quota exceeded for online_prediction_requests_per_base_model per day.",
             "details":[{"@type":"type.googleapis.com/google.rpc.QuotaFailure",
                         "violations":[{"quotaId":"GenerateVideoRequestsPerDayPerProjectPerModel"}]}]}
            """)!.AsObject();
        var now = new DateTimeOffset(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);

        var error = GoogleErrors.FromOperationStatus(status, "g", "veo", new FixedTime(now));

        Assert.Equal(LlmErrorKind.QuotaExhausted, error.Kind);
        Assert.Equal("GenerateVideoRequestsPerDayPerProjectPerModel", error.ProviderCode);
        Assert.True(error.QuotaResetAt > now);
    }

    [Fact]
    public void Veo_operation_that_ends_with_an_error_has_the_kind_from_the_gRPC_code()
    {
        var root = JsonNode.Parse(VideoFixture("veo-1-start.json"))!.AsObject();
        root["done"] = true;
        root["error"] = new JsonObject { ["code"] = 3, ["message"] = "Video generation blocked: violates usage guidelines." };

        var state = GoogleVideoProvider.ParseVeoState(root, "g", "veo-3.1-lite-generate-001");

        Assert.Equal(VideoOperationStatus.Failed, state.Status);
        Assert.Equal(LlmErrorKind.ContentFiltered, state.Error!.Kind);   // mapping 3 to ServerError would trip the circuit breaker and fail over with the same prompt
    }

    [Fact]
    public void Clip_cache_limited_by_bytes_and_time_evicts_the_oldest_entries()
    {
        var clock = new FixedTime(new DateTimeOffset(2026, 11, 12, 12, 0, 0, TimeSpan.Zero));
        var cache = new VideoResultCache(maxBytes: 250, TimeSpan.FromMinutes(10), clock);

        cache.Add("a", Completed("a", 100));
        cache.Add("b", Completed("b", 100));
        cache.Add("c", Completed("c", 100));                               // 300 > 250, so the oldest entry "a" is evicted
        cache.Add("ogromny", Completed("ogromny", 500));                   // larger than the whole limit, so it is not cached

        Assert.False(cache.TryGet("a", out _));
        Assert.True(cache.TryGet("b", out _));
        Assert.True(cache.TryGet("c", out _));
        Assert.False(cache.TryGet("ogromny", out _));
        Assert.Equal(200, cache.Bytes);

        clock.Now = clock.Now.AddMinutes(11);
        Assert.False(cache.TryGet("c", out _));
        Assert.Equal(0, cache.Bytes);

        var ids = new RecentIds(capacity: 2, TimeSpan.FromHours(1), clock);
        ids.Add("1");
        ids.Add("2");
        ids.Add("3");
        Assert.False(ids.Contains("1"));                                   // the oldest one, not an arbitrary one
        Assert.True(ids.Contains("2") && ids.Contains("3"));
    }

    [Fact]
    public async Task In_memory_budget_settles_a_durable_reservation_once_and_charges_the_cost_without_a_reservation()
    {
        ILlmBudget budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        var request = new BudgetRequest(Payer, "klip", "omni", 0.30m, "USD");
        var reservation = await budget.ReserveAsync(request, Ct);
        var durable = budget.ExportDurableState(reservation)!;

        Assert.Equal(BudgetSettlement.Settled, await budget.SettleDurableAsync(reservation, 0.10m, Ct));
        Assert.Equal(BudgetSettlement.AlreadySettled, await budget.SettleDurableAsync(budget.RestoreDurableReservation(request, durable)!, 0.10m, Ct));
        Assert.Equal(0.10m, ((InMemoryLlmBudget)budget).Spent(Payer.Tenant).Today);

        // A reservation unknown to the budget (for example from another process): the cost is charged anyway.
        var foreign = budget.RestoreDurableReservation(request, $"{Guid.NewGuid():N}|{durable.Split('|')[1]}|{durable.Split('|')[2]}")!;
        Assert.Equal(BudgetSettlement.SettledWithoutReservation, await budget.SettleDurableAsync(foreign, 0.05m, Ct));
        Assert.Equal(0.15m, ((InMemoryLlmBudget)budget).Spent(Payer.Tenant).Today);
    }

    /// <summary>A handle collected after a restart, before any other call of the tenant, still counts toward the tenant's limit.</summary>
    [Fact]
    public async Task Restarted_in_memory_budget_charges_a_collected_operation_to_the_tenant()
    {
        ILlmBudget before = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        var request = new BudgetRequest(Payer, "klip", "omni", 0.30m, "USD");
        var durable = before.ExportDurableState(await before.ReserveAsync(request, Ct))!;

        var after = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 0.40m));
        ILlmBudget restarted = after;
        Assert.Equal(BudgetSettlement.SettledWithoutReservation,
            await restarted.SettleDurableAsync(restarted.RestoreDurableReservation(request, durable)!, 0.25m, Ct));

        Assert.Equal((0.25m, 0.25m), (after.Spent(Payer.Tenant).Today, after.Spent(Payer.Tenant).ThisMonth));
        await Assert.ThrowsAsync<LlmException>(() => after.ReserveAsync(request, Ct).AsTask());
    }

    private static VideoOperation Completed(string id, int bytes) => new(
        id,
        id,
        "klip",
        "omni",
        "g",
        "gemini-omni-1.2-flash",
        VideoOperationStatus.Completed,
        Result: new VideoGenerationResult(
            [new Microsoft.Extensions.AI.DataContent(new byte[bytes], "video/mp4")],
            "omni",
            "g",
            "gemini-omni-1.2-flash",
            4,
            "720p",
            false,
            null,
            0m,
            "USD"));

    private sealed class PollDeadlineClock(TimeSpan? pollInterval = null) : TimeProvider
    {
        internal const int TimeoutSeconds = 37;
        internal static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(37);
        private readonly TimeSpan _pollInterval = pollInterval ?? Interval;
        internal TaskCompletionSource<ITimer> Poll { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<ITimer> Deadline { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var gate = dueTime == _pollInterval ? Poll : dueTime == TimeSpan.FromSeconds(TimeoutSeconds) ? Deadline : null;
            if (gate is null || gate.Task.IsCompleted)
                return TimeProvider.System.CreateTimer(callback, state, dueTime, period);

            var timer = TimeProvider.System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
            if (!gate.TrySetResult(timer))
                timer.Change(dueTime, period);
            return timer;
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>The budget store cancels settlement independently of the caller.</summary>
    private sealed class CancelledSettlementBudget(ILlmBudget inner) : ILlmBudget
    {
        public bool Cancelled { get; set; } = true;

        public ValueTask<BudgetReservation> ReserveAsync(BudgetRequest request, CancellationToken cancellationToken) => inner.ReserveAsync(request, cancellationToken);

        public ValueTask SettleAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken) =>
            Cancelled ? throw new OperationCanceledException("the store cancelled the operation") : inner.SettleAsync(reservation, actualCost, cancellationToken);

        public string? ExportDurableState(BudgetReservation reservation) => inner.ExportDurableState(reservation);

        public BudgetReservation? RestoreDurableReservation(BudgetRequest request, string durableState) => inner.RestoreDurableReservation(request, durableState);

        public ValueTask<BudgetSettlement> SettleDurableAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken) =>
            Cancelled ? throw new OperationCanceledException("the store cancelled the operation") : inner.SettleDurableAsync(reservation, actualCost, cancellationToken);
    }

    /// <summary>An application budget with only the required operations.</summary>
    private sealed class PlainBudget : ILlmBudget
    {
        public bool Refuses { get; init; }

        public List<BudgetRequest> Requests { get; } = [];

        public List<decimal> Settled { get; } = [];

        public ValueTask<BudgetReservation> ReserveAsync(BudgetRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Refuses ? throw new LlmException(LlmErrorKind.BudgetExceeded, "limit wyczerpany") : ValueTask.FromResult(new BudgetReservation(request));
        }

        public ValueTask SettleAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken)
        {
            Settled.Add(actualCost);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingSink : ILlmUsageSink
    {
        private readonly ConcurrentQueue<LlmUsageRecord> _queue = new();

        public IReadOnlyList<LlmUsageRecord> Records => [.. _queue];

        public ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken)
        {
            _queue.Enqueue(record);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CallbackSink(Func<LlmUsageRecord, Task> callback) : ILlmUsageSink
    {
        private readonly ConcurrentQueue<LlmUsageRecord> _queue = new();

        public IReadOnlyList<LlmUsageRecord> Records => [.. _queue];

        public async ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken)
        {
            _queue.Enqueue(record);
            await callback(record);
        }
    }

    private sealed class SyncProgress(Action<VideoOperation> handler) : IProgress<VideoOperation>
    {
        public void Report(VideoOperation value) => handler(value);
    }

    [Fact]
    public async Task Two_clips_skip_a_model_with_one_clip_per_request()
    {
        await using var omni = new FaultyProvider(FaultyReply.Body(VideoFixture("omni-text-1-start.json")));
        await using var veo = new FaultyProvider(FaultyReply.Body(VideoFixture("veo-1-start.json")));
        await using var sp = Host(omni.Url, veo.Url);

        var operation = await sp.GetRequiredService<IZiarno>().Video("klip").StartVideoAsync(
            new VideoGenerationRequest("Wahadło."), new VideoGenerationOptions { Count = 2 }, Ct);

        Assert.Equal("veo-lite", operation.ModelAlias);                    // Omni produces one clip per request
        Assert.Equal(0, omni.Connections);
        Assert.Contains("\"sampleCount\":2", Assert.Single(veo.Bodies), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_clips_without_a_model_that_produces_them_fail_before_the_paid_start()
    {
        await using var omni = new FaultyProvider(FaultyReply.Body(VideoFixture("omni-text-1-start.json")));
        await using var sp = Host(omni.Url);

        var error = await Assert.ThrowsAsync<NotSupportedException>(() => sp.GetRequiredService<IZiarno>().Video("klip").StartVideoAsync(
            new VideoGenerationRequest("Wahadło."), new VideoGenerationOptions { Count = 2 }, Ct));

        Assert.Contains("requested 2", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, omni.Connections);
    }

    [Fact]
    public async Task Omni_receives_the_ban_on_audio_and_people_in_the_prompt()
    {
        await using var omni = new FaultyProvider(
            FaultyReply.Body(VideoFixture("omni-text-1-start.json")),
            FaultyReply.Body(VideoFixture("omni-text-1-start.json")));
        await using var sp = Host(omni.Url);
        var video = sp.GetRequiredService<IZiarno>().Video("klip");

        await video.StartVideoAsync(new VideoGenerationRequest("A volcano."), cancellationToken: Ct);
        await video.StartVideoAsync(
            new VideoGenerationRequest("A volcano."),
            new VideoGenerationOptions { Audio = false, PersonGeneration = "dont_allow" },
            Ct);

        Assert.Equal("A volcano.", Prompt(0));                              // by default the prompt has nothing added
        var restricted = Prompt(1);
        Assert.StartsWith("A volcano.", restricted, StringComparison.Ordinal);
        Assert.Contains("no narration", restricted, StringComparison.Ordinal);
        Assert.Contains("Do not show any people", restricted, StringComparison.Ordinal);

        string Prompt(int index) => (string?)JsonNode.Parse(omni.Bodies[index])!["input"]![0]!["content"]![0]!["text"] ?? "";
    }

    [Fact]
    public async Task Five_seconds_skip_Veo_and_go_to_Omni()
    {
        await using var omni = new FaultyProvider(FaultyReply.Body(VideoFixture("omni-text-1-start.json")));
        await using var veo = new FaultyProvider(FaultyReply.Body(VideoFixture("veo-1-start.json")));
        await using var sp = Host(omni.Url, veo.Url, configure: o =>
        {
            o.Video.Tasks["klip"].Model = "veo-lite";
            o.Video.Tasks["klip"].Fallback = ["omni"];
        });

        var operation = await sp.GetRequiredService<IZiarno>().Video("klip").StartVideoAsync(
            new VideoGenerationRequest("Wahadło."), new VideoGenerationOptions { DurationSeconds = 5 }, Ct);

        Assert.Equal("omni", operation.ModelAlias);                        // Veo 3.1 accepts only 4, 6 and 8 s
        Assert.Equal(0, veo.Connections);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(7)]
    public void Duration_that_Veo_does_not_accept_stops_application_startup(int seconds)
    {
        using var sp = Host("http://127.0.0.1:1/", "http://127.0.0.1:1/", configure: o =>
        {
            o.Video.Tasks["klip"].Model = "veo-lite";
            o.Video.Tasks["klip"].Fallback = [];
            o.Video.Tasks["klip"].DurationSeconds = seconds;
        });

        var error = Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IZiarno>());

        Assert.Contains($"duration of {seconds} s", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Only Omni accepts 5 s and only Veo accepts two clips; no model accepts both together.</summary>
    [Fact]
    public void Settings_that_no_model_accepts_together_stop_startup()
    {
        using var sp = Host("http://127.0.0.1:1/", "http://127.0.0.1:1/", configure: o =>
        {
            o.Video.Tasks["klip"].DurationSeconds = 5;
            o.Video.Tasks["klip"].Count = 2;
        });

        var error = Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IZiarno>());

        Assert.Contains("number of clips together", error.Message, StringComparison.Ordinal);
    }
}
