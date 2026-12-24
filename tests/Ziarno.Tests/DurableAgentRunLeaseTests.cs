#pragma warning disable ZIARNO033
#pragma warning disable ZIARNO026
#pragma warning disable ZIARNO013
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Activities;
using Ziarno.Agents;
using Ziarno.Anthropic;
using Ziarno.Budgets;
using Ziarno.Testing;
using Ziarno.Tools;
using Ziarno.Tools.Execution;

namespace Ziarno.Tests;

public sealed class DurableAgentRunLeaseTests
{
    public static TheoryData<string> StoreKinds => ["memory", "sqlite"];

    [Fact]
    public async Task Background_lease_renewal_keeps_slow_step_exclusive_and_cancels_when_lease_is_lost()
    {
        var clock = new TimerDrivenClock(new DateTimeOffset(2026, 12, 6, 8, 0, 0, TimeSpan.Zero));
        var store = new InMemoryAgentRunStore(clock);

        var toolStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTool = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var toolCount = 0;
        var toolbox = new Toolbox();
        toolbox.Read(AIFunctionFactory.Create(async (string litera, CancellationToken ct) =>
        {
            Interlocked.Increment(ref toolCount);
            toolStarted.TrySetResult();
            await releaseTool.Task.WaitAsync(ct);
            return $"wolny:{litera}";
        }, "otworz_skrzynke"), trusted: true);

        await using var provider = new FaultyProvider(
            RecordedAnthropic("anthropic-thinking-tool.json"),
            RecordedAnthropic("anthropic-thinking-dropped.json"));
        using var host = BuildRecordedAnthropicHost(provider);
        var ziarno = host.GetRequiredService<IZiarno>();

        var req = new AgentRunRequest
        {
            Tenant = "firma-lease",
            User = "jan",
            TaskName = "default",
            Prompt = "Wolny krok",
            WriteMode = ToolWriteMode.Suggest,
            Limits = new AgentRunLimits { LeaseDuration = TimeSpan.FromSeconds(6) },
        };

        var runner = new DurableAgentRunner(ziarno, store, toolbox, time: clock);
        var runTask = runner.StartOrResumeAsync(req, Ct);
        await toolStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        // Advance the clock several times by 2.5 s (15 s in total > the 6 s lease): the background renewal must keep the lease.
        var active = (await store.ListRunsAsync("firma-lease", cancellationToken: Ct)).Single();
        for (var i = 0; i < 6; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(2500));
            await Task.Delay(25, Ct);
            var thief = await store.TryAcquireLeaseAsync("firma-lease", active.RunId, "worker-intruz", TimeSpan.FromSeconds(6), Ct);
            Assert.Null(thief);
        }

        releaseTool.TrySetResult();
        var completed = await runTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(AgentRunStatus.Completed, completed.Run.Status);
        Assert.Equal(1, Volatile.Read(ref toolCount));

        // Scenario 2: when the lease is lost in the store during a step, the heartbeat cancels the step and returns LeaseContended.
        var tool2Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tool2Canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowToolbox = new Toolbox();
        slowToolbox.Read(AIFunctionFactory.Create(async (string litera, CancellationToken ct) =>
        {
            tool2Started.TrySetResult();
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(1), ct);
                return "never";
            }
            catch (OperationCanceledException)
            {
                tool2Canceled.TrySetResult();
                throw;
            }
        }, "otworz_skrzynke"), trusted: true);

        await using var provider2 = new FaultyProvider(RecordedAnthropic("anthropic-thinking-tool.json"));
        using var host2 = BuildRecordedAnthropicHost(provider2);
        var runnerLost = new DurableAgentRunner(host2.GetRequiredService<IZiarno>(), store, slowToolbox, time: clock);
        var req2 = req with { Tenant = "firma-lost" };
        var lostTask = runnerLost.StartOrResumeAsync(req2, Ct);
        await tool2Started.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        var active2 = (await store.ListRunsAsync("firma-lost", cancellationToken: Ct)).Single();
        // Take the lease away directly (simulates a lost lease or a takeover by another worker).
        await store.ReleaseLeaseAsync("firma-lost", active2.RunId, active2.LeaseFence, Ct);
        var takeover = await store.TryAcquireLeaseAsync("firma-lost", active2.RunId, "worker-2", TimeSpan.FromMinutes(2), Ct);
        Assert.NotNull(takeover);

        // The next timer cycle detects the lost lease and stops the running step immediately.
        clock.Advance(TimeSpan.FromSeconds(3));
        await tool2Canceled.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        var lostResult = await lostTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(lostResult.LeaseContended);
    }

    private static FaultyReply RecordedAnthropic(string name) =>
        FaultyReply.Body(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name)));

    private static ServiceProvider BuildRecordedAnthropicHost(FaultyProvider provider)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["anthropic"] = new() { Type = "Anthropic", Endpoint = provider.Url, ApiKey = "test-key" };
            o.Models["haiku"] = new()
            {
                Provider = "anthropic",
                Model = "claude-haiku-5-5",
                Pricing = new() { Currency = "USD", InputPerMillion = 1.00m, OutputPerMillion = 5.00m, CachedInputPerMillion = 0.10m, CacheWriteInputPerMillion = 1.25m },
            };
            o.Tasks["default"] = new() { Model = "haiku" };
        }).AddAnthropic();
        return services.BuildServiceProvider();
    }

    internal sealed class TimerDrivenClock(DateTimeOffset start) : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return _now;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            lock (_gate)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            List<(TimerCallback Callback, object? State)> due = [];
            lock (_gate)
            {
                _now += delta;
                foreach (var timer in _timers)
                {
                    if (timer.ShouldFire(_now))
                    {
                        due.Add((timer.Callback, timer.State));
                    }
                }
            }

            foreach (var (cb, st) in due)
            {
                cb(st);
            }
        }

        private void Remove(ManualTimer timer)
        {
            lock (_gate)
            {
                _timers.Remove(timer);
            }
        }

        private sealed class ManualTimer(TimerDrivenClock owner, TimerCallback callback, object? state) : ITimer
        {
            private DateTimeOffset? _nextDue;
            private TimeSpan _period = Timeout.InfiniteTimeSpan;
            private bool _disposed;

            public TimerCallback Callback => callback;
            public object? State => state;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._gate)
                {
                    if (_disposed) return false;
                    _period = period;
                    _nextDue = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
                    return true;
                }
            }

            public bool ShouldFire(DateTimeOffset now)
            {
                if (_disposed || _nextDue is not { } due || due > now)
                {
                    return false;
                }

                _nextDue = _period == Timeout.InfiniteTimeSpan || _period <= TimeSpan.Zero ? null : now + _period;
                return true;
            }

            public void Dispose()
            {
                lock (owner._gate)
                {
                    _disposed = true;
                    _nextDue = null;
                }

                owner.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class ScriptedChatClient(IReadOnlyList<Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse>> handlers) : IChatClient
    {
        private int _index;
        public int CallCount => _index;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var list = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
            if (_index >= handlers.Count)
            {
                throw new InvalidOperationException($"Unexpected call #{_index + 1} in ScriptedChatClient.");
            }

            return Task.FromResult(handlers[_index++](list, options));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

}
