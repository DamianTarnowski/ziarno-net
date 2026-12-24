using System.Collections.Concurrent;
using Ziarno.Budgets;

namespace Ziarno.Tests;

// Lifecycle and metadata only. Probe is neither an LLM client nor a model response.
public sealed class ZiarnoContextStreamTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly ZiarnoContext Caller = Context("caller", "caller-op");
    private static readonly ZiarnoContext A = Context("tenant-a", "operation-a");
    private static readonly ZiarnoContext B = Context("tenant-b", "operation-b");

    [Fact]
    public void Null_factory_is_rejected_at_the_call_without_changing_Caller()
    {
        using var caller = Caller.Use();
        Assert.Throws<ArgumentNullException>(() => A.RunStream<int>(null!));
        Assert.Equal(Caller, ZiarnoContext.Capture());
    }

    [Fact]
    public async Task Without_MoveNext_neither_the_factory_nor_initialization_nor_dispose_of_the_source_runs()
    {
        using var caller = Caller.Use();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var probe = new Probe();
        var calls = 0;
        var stream = A.RunStream<int>(_ => { calls++; return probe; });
        var iterator = stream.GetAsyncEnumerator(cancelled.Token);
        Assert.Equal(Caller, ZiarnoContext.Capture());
        await iterator.DisposeAsync();
        await iterator.DisposeAsync();
        Assert.Equal(0, calls);
        Assert.Empty(probe.Seen);
        Assert.Equal(0, probe.Disposals);
        Assert.Equal(Caller, ZiarnoContext.Capture());
    }

    [Fact]
    public async Task Factory_Move_Current_and_Dispose_share_one_context_and_Caller_is_restored_every_time()
    {
        using var caller = Caller.Use();
        using var token = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var probe = new Probe();
        var factoryCalls = 0;
        var stream = A.RunStream<int>(ct =>
        {
            Assert.Equal(token.Token, ct);
            Assert.Equal(A, ZiarnoContext.Capture());
            factoryCalls++;
            return probe;
        });
        var iterator = stream.GetAsyncEnumerator(token.Token);
        Assert.True(await iterator.MoveNextAsync());
        Assert.Equal(Caller, ZiarnoContext.Capture());
        Assert.Equal(1, iterator.Current);
        Assert.Equal(token.Token, probe.Token);
        using (B.Use())
        {
            Assert.False(await iterator.MoveNextAsync());
            Assert.Equal(B, ZiarnoContext.Capture());
            await iterator.DisposeAsync();
            Assert.Equal(B, ZiarnoContext.Capture());
        }
        Assert.Equal(Caller, ZiarnoContext.Capture());
        Assert.Equal(1, factoryCalls);
        Assert.Equal(1, probe.Disposals);
        Assert.All(probe.Seen, seen => Assert.Equal(A, seen.Context));
        Assert.Contains(probe.Seen, seen => seen.Phase == "current");
        Assert.Contains(probe.Seen, seen => seen.Phase == "move-after-await");
        Assert.Contains(probe.Seen, seen => seen.Phase == "dispose-after-await");
        Assert.Equal("parent-operation-a", A.AiOperation!.ParentId);
        Assert.Equal("version-operation-a", A.AiOperation.Version);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Empty_fields_clear_the_Caller_context_instead_of_inheriting_it(bool decisionOnly)
    {
        using var caller = Caller.Use();
        var context = new ZiarnoContext(null, null, decisionOnly ? "decision-only" : null);
        var expected = decisionOnly ? context : null;
        var probe = new Probe();
        await foreach (var _ in context.RunStream<int>(_ =>
        {
            Assert.Equal(expected, ZiarnoContext.Capture());
            Assert.Null(LlmBudget.Subject);
            Assert.Null(AiOperationScope.Current);
            return probe;
        }).WithCancellation(Ct)) Assert.Equal(Caller, ZiarnoContext.Capture());
        Assert.All(probe.Seen, seen => Assert.Equal(expected, seen.Context));
        Assert.Equal(Caller, ZiarnoContext.Capture());
    }

    [Fact]
    public async Task Factory_error_or_null_preserves_the_exception_and_Caller()
    {
        using var caller = Caller.Use();
        var failure = new InvalidOperationException("factory");
        var stream = A.RunStream<int>(_ =>
        {
            Assert.Equal(A, ZiarnoContext.Capture());
            throw failure;
        });
        var iterator = stream.GetAsyncEnumerator(Ct);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(async () => { _ = await iterator.MoveNextAsync(); }));
        await iterator.DisposeAsync();
        Assert.Equal(Caller, ZiarnoContext.Capture());

        var invalid = A.RunStream<int>(_ => null!).GetAsyncEnumerator(Ct);
        await Assert.ThrowsAsync<NullReferenceException>(async () => { _ = await invalid.MoveNextAsync(); });
        await invalid.DisposeAsync();
        Assert.Equal(Caller, ZiarnoContext.Capture());
    }

    [Fact]
    public async Task GetAsyncEnumerator_error_does_not_dispose_an_enumerator_that_was_never_obtained()
    {
        using var caller = Caller.Use();
        var failure = new InvalidOperationException("init");
        var probe = new Probe { InitFailure = failure };
        var iterator = A.RunStream<int>(_ => probe).GetAsyncEnumerator(Ct);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(async () => { _ = await iterator.MoveNextAsync(); }));
        await iterator.DisposeAsync();
        Assert.Equal(0, probe.Disposals);
        Assert.Equal(A, Assert.Single(probe.Seen).Context);
        Assert.Equal(Caller, ZiarnoContext.Capture());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Error_in_a_step_or_Current_passes_through_unwrapped_and_disposes_once(bool current)
    {
        using var caller = Caller.Use();
        var failure = new InvalidOperationException(current ? "current" : "move");
        var probe = new Probe { MoveFailure = current ? null : failure, CurrentFailure = current ? failure : null };
        var iterator = A.RunStream<int>(_ => probe).GetAsyncEnumerator(Ct);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(async () => { _ = await iterator.MoveNextAsync(); }));
        Assert.Equal(Caller, ZiarnoContext.Capture());
        await iterator.DisposeAsync();
        Assert.Equal(1, probe.Disposals);
        Assert.All(probe.Seen, seen => Assert.Equal(A, seen.Context));
    }

    [Fact]
    public async Task Dispose_error_passes_through_unwrapped_and_restores_Caller()
    {
        using var caller = Caller.Use();
        var failure = new InvalidOperationException("dispose");
        var probe = new Probe { DisposeFailure = failure };
        var iterator = A.RunStream<int>(_ => probe).GetAsyncEnumerator(Ct);
        Assert.True(await iterator.MoveNextAsync());
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(async () => await iterator.DisposeAsync()));
        Assert.Equal(1, probe.Disposals);
        Assert.All(probe.Seen, seen => Assert.Equal(A, seen.Context));
        Assert.Equal(Caller, ZiarnoContext.Capture());
    }

    [Fact]
    public async Task Simultaneous_Move_and_Dispose_errors_follow_standard_finally_semantics_and_Dispose_wins()
    {
        using var caller = Caller.Use();
        var cleanup = new InvalidOperationException("dispose");
        var probe = new Probe { MoveFailure = new("move"), DisposeFailure = cleanup };
        var iterator = A.RunStream<int>(_ => probe).GetAsyncEnumerator(Ct);
        Assert.Same(cleanup, await Assert.ThrowsAsync<InvalidOperationException>(async () => { _ = await iterator.MoveNextAsync(); }));
        Assert.Equal(1, probe.Disposals);
        Assert.Equal(Caller, ZiarnoContext.Capture());
    }

    [Fact]
    public async Task Cancellation_reaches_the_factory_and_the_source_without_a_policy_of_the_wrapper()
    {
        using var caller = Caller.Use();
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var probe = new Probe
        {
            OnMove = async (number, ct) =>
            {
                if (number == 1) return true;
                await Task.Delay(Timeout.Infinite, ct);
                return false;
            },
        };
        var iterator = A.RunStream<int>(ct =>
        {
            Assert.Equal(stopped.Token, ct);
            return probe;
        }).GetAsyncEnumerator(stopped.Token);
        Assert.True(await iterator.MoveNextAsync());
        stopped.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { _ = await iterator.MoveNextAsync(); });
        Assert.Equal(stopped.Token, error.CancellationToken);
        Assert.Equal(stopped.Token, probe.Token);
        Assert.Equal(1, probe.Disposals);
        Assert.Equal(Caller, ZiarnoContext.Capture());
    }

    [Fact]
    public async Task Cancelled_token_adds_no_refusal_when_the_source_deliberately_ignores_it()
    {
        using var caller = Caller.Use();
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        var probe = new Probe();
        var values = new List<int>();
        await foreach (var value in A.RunStream<int>(ct =>
        {
            Assert.Equal(stopped.Token, ct);
            return probe;
        }).WithCancellation(stopped.Token)) values.Add(value);
        Assert.Equal(new[] { 1 }, values);
        Assert.Equal(stopped.Token, probe.Token);
        Assert.Equal(1, probe.Disposals);
        Assert.Equal(Caller, ZiarnoContext.Capture());
    }

    [Fact]
    public async Task Successive_enumerations_have_separate_state_and_the_same_operation_ID()
    {
        using var caller = Caller.Use();
        var probes = new List<Probe>();
        var stream = A.RunStream<int>(_ => { var probe = new Probe(); probes.Add(probe); return probe; });
        for (var n = 0; n < 2; n++)
        {
            var values = new List<int>();
            await foreach (var value in stream.WithCancellation(Ct)) values.Add(value);
            Assert.Equal(new[] { 1 }, values);
        }
        Assert.Equal(2, probes.Count);
        Assert.NotSame(probes[0], probes[1]);
        Assert.All(probes, probe =>
        {
            Assert.Equal(1, probe.Disposals);
            Assert.All(probe.Seen, seen => Assert.Equal(A, seen.Context));
        });
        Assert.Equal(Caller, ZiarnoContext.Capture());
    }

    [Fact]
    public async Task Parallel_enumerators_do_not_mix_tenant_actor_decision_or_operation()
    {
        using var caller = Caller.Use();
        var arrived = 0;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> Barrier(int number, CancellationToken ct)
        {
            if (number > 1) return Task.FromResult(false);
            if (Interlocked.Increment(ref arrived) == 2) both.TrySetResult();
            return Wait();
            async Task<bool> Wait() { await both.Task.WaitAsync(TimeSpan.FromSeconds(15), ct); return true; }
        }
        var first = new Probe { OnMove = Barrier };
        var second = new Probe { OnMove = Barrier };
        await Task.WhenAll(Drain(A, first), Drain(B, second));
        Assert.All(first.Seen, seen => Assert.Equal(A, seen.Context));
        Assert.All(second.Seen, seen => Assert.Equal(B, seen.Context));
        Assert.Equal(Caller, ZiarnoContext.Capture());
        static async Task Drain(ZiarnoContext context, Probe probe)
        {
            await foreach (var _ in context.RunStream<int>(_ => probe).WithCancellation(Ct))
                Assert.Equal(Caller, ZiarnoContext.Capture());
        }
    }

    [Fact]
    public async Task Foreign_AsyncLocal_comes_from_the_current_Caller_and_not_from_the_time_of_creation()
    {
        using var caller = Caller.Use();
        var marker = new AsyncLocal<string?> { Value = "utworzenie" };
        var probe = new Probe();
        var stream = A.RunStream<int>(_ =>
        {
            Assert.Equal("enumeracja", marker.Value);
            Assert.Equal(A, ZiarnoContext.Capture());
            return probe;
        });
        marker.Value = "enumeracja";
        await foreach (var _ in stream.WithCancellation(Ct)) Assert.Equal("enumeracja", marker.Value);
        Assert.Equal("enumeracja", marker.Value);
        Assert.Equal(Caller, ZiarnoContext.Capture());
    }

    private static ZiarnoContext Context(string tenant, string operation) => new(tenant, tenant + "-actor", tenant + "-decision")
    {
        AiOperation = new(operation, "stream") { ParentId = "parent-" + operation, Version = "version-" + operation },
    };

    private sealed record Seen(string Phase, ZiarnoContext? Context);

    private sealed class Probe : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        internal ConcurrentQueue<Seen> Seen { get; } = new();
        internal CancellationToken Token { get; private set; }
        internal int Disposals { get; private set; }
        internal InvalidOperationException? InitFailure { get; init; }
        internal InvalidOperationException? MoveFailure { get; init; }
        internal InvalidOperationException? CurrentFailure { get; init; }
        internal InvalidOperationException? DisposeFailure { get; init; }
        internal Func<int, CancellationToken, Task<bool>>? OnMove { get; init; }
        private int _moves;

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            Observe("init");
            Token = cancellationToken;
            if (InitFailure is { } failure) throw failure;
            return this;
        }
        public int Current
        {
            get
            {
                Observe("current");
                if (CurrentFailure is { } failure) throw failure;
                return _moves;
            }
        }
        public async ValueTask<bool> MoveNextAsync()
        {
            Observe("move-before-await");
            await Task.Yield();
            Observe("move-after-await");
            if (MoveFailure is { } failure) throw failure;
            var number = ++_moves;
            return OnMove is { } move ? await move(number, Token) : number <= 1;
        }
        public async ValueTask DisposeAsync()
        {
            Observe("dispose-before-await");
            Disposals++;
            await Task.Yield();
            Observe("dispose-after-await");
            if (DisposeFailure is { } failure) throw failure;
        }
        private void Observe(string phase) => Seen.Enqueue(new(phase, ZiarnoContext.Capture()));
    }
}
