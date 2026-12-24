using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Ziarno.Activities;
using Ziarno.Pipeline;

namespace Ziarno.Tests;

/// <summary>Lifetime of real tasks and participations, without a client or a model response.</summary>
public sealed class AiActivityTests
{
    private static readonly AiActivityOwner Owner = new("synthetic-app", "synthetic-person");
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Activity(Func<ValueTask>? acknowledge = null, AiActivityOwner? owner = null) : AiActivity(owner ?? AiActivityTests.Owner)
    {
        public int Acknowledgements;
        public int Unconfirmed;
        public ConcurrentQueue<Exception> Failures { get; } = new();
        protected override ValueTask OnCompletedAsync() { Interlocked.Increment(ref Acknowledgements); return acknowledge?.Invoke() ?? ValueTask.CompletedTask; }
        protected override void OnUnconfirmed() => Interlocked.Increment(ref Unconfirmed);
        protected override void OnFailure(Exception error) => Failures.Enqueue(error);
        public void Cancel() => RequestCancellation();
    }

    [Fact]
    public void All_activity_contracts_are_experimental_and_result_hierarchies_cannot_be_extended_externally()
    {
        var types = typeof(AiActivity).Assembly.GetExportedTypes().Where(type => type.Namespace == "Ziarno.Activities").ToArray();
        Assert.NotEmpty(types);
        Assert.All(types, type => Assert.Equal("ZIARNO026", type.GetCustomAttribute<ExperimentalAttribute>()?.DiagnosticId));
        foreach (var type in new[] { typeof(AiActivityDecision), typeof(AiActivityAdmission), typeof(AiActivityDrainResult) })
        {
            var constructors = type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.NotEmpty(constructors);
            Assert.All(constructors, constructor => Assert.True(constructor.IsFamilyAndAssembly));
            Assert.All(type.GetNestedTypes(BindingFlags.Public), nested => Assert.True(nested.IsSealed));
        }
    }

    [Fact]
    public async Task Retained_work_keeps_completion_open_after_the_root_is_disposed()
    {
        var activity = new Activity();
        var retained = activity.Retain();
        await activity.DisposeAsync();
        await activity.DisposeAsync();
        Assert.False(activity.Completion.IsCompleted);
        Assert.Equal(0, activity.Acknowledgements);
        Assert.Throws<InvalidOperationException>(activity.Retain);
        await retained.DisposeAsync();
        await retained.DisposeAsync();
        await activity.Completion;
        Assert.Equal(1, activity.Acknowledgements);
    }

    [Fact]
    public async Task Retained_scope_can_transfer_work_after_the_root_has_closed()
    {
        await using var activity = new Activity();
        await using var other = new Activity();
        await using var hook = activity.RetainWork();
        await activity.DisposeAsync();
        AiActivity.RetainedWork queued;
        using (hook.Use())
        using (other.Use())
        using (activity.Use())
        {
            await using var nested = activity.Retain();
            queued = Assert.IsType<AiActivity.RetainedWork>(AiActivity.RetainCurrentWork());
            Assert.Same(activity, AiActivity.Current);
        }
        await using (queued)
        {
            await hook.DisposeAsync();
            Assert.False(activity.Completion.IsCompleted);
            using (queued.Use()) Assert.Same(activity, AiActivity.Current);
        }
        await activity.Completion;
        Assert.Equal(1, activity.Acknowledgements);
    }

    [Fact]
    public async Task A_copied_context_cannot_transfer_work_after_the_ambient_scope_closes()
    {
        await using var activity = new Activity();
        await using var other = new Activity();
        await using var hook = activity.RetainWork();
        var resume = Signal();
        Task stale;
        using (hook.Use()) stale = AttemptFromCopiedContextAsync();
        resume.SetResult();
        await stale.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Rejecting the copy does not release a valid participation, which can be entered again with Use.
        using (hook.Use())
        {
            Assert.True(AiActivity.TryRetainCurrentWork(out var current));
            await using var child = Assert.IsType<AiActivity.RetainedWork>(current);
        }

        async Task AttemptFromCopiedContextAsync()
        {
            using var interleaved = other.Use();
            using var nested = activity.Use();
            await resume.Task;
            Assert.False(AiActivity.TryRetainCurrentWork(out var rejected));
            Assert.Null(rejected);
            Assert.Throws<InvalidOperationException>(() => activity.RetainWork());
        }
    }

    [Fact]
    public async Task A_copied_context_cannot_transfer_a_released_participation_even_with_an_open_root()
    {
        await using var activity = new Activity();
        await using var hook = activity.RetainWork();
        var resume = Signal();
        Task stale;
        using (hook.Use()) stale = AttemptFromCopiedContextAsync();
        try
        {
            await hook.DisposeAsync();
            Assert.False(activity.Completion.IsCompleted);
            resume.TrySetResult();
            await stale.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            resume.TrySetResult();
            await stale.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        }

        async Task AttemptFromCopiedContextAsync()
        {
            await resume.Task;
            Assert.Throws<InvalidOperationException>(() => AiActivity.RetainCurrentWork());
        }
    }

    [Fact]
    public async Task Invoke_restores_the_caller_even_when_a_synchronous_wrapper_transfers_a_nested_scope()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var request = new Activity();
        await using var nested = new Activity();
        var resume = Signal();
        using (request.Use())
        {
            await using var retained = request.RetainWork();
            var pending = retained.Invoke(() => CompleteAsync(nested.Use()));
            try
            {
                Assert.Same(request, AiActivity.Current);
            }
            finally { resume.TrySetResult(); }
            await pending.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Same(request, AiActivity.Current);
        }
        Assert.Null(AiActivity.Current);

        async Task CompleteAsync(IDisposable scope)
        {
            using (scope)
            {
                await resume.Task;
                Assert.Same(nested, AiActivity.Current);
            }
        }
    }

    [Fact]
    public async Task Hedge_body_and_callback_retain_work_after_dispatch_has_returned()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var activity = new Activity();
        var resume = Signal();
        var callback = new TaskCompletionSource<AiActivity.RetainedWork?>(TaskCreationOptions.RunContinuationsAsynchronously);
        HedgeCancellation attempt;
        Task body;
        using (activity.Use())
        {
            attempt = new HedgeCancellation(CancellationToken.None);
            body = attempt.InvokeActivity(async () =>
            {
                _ = attempt.Token.Register(() =>
                {
                    try { callback.TrySetResult(AiActivity.RetainCurrentWork()); }
                    catch (Exception error) { callback.TrySetException(error); }
                });
                await resume.Task;
                await using var work = Assert.IsType<AiActivity.RetainedWork>(AiActivity.RetainCurrentWork());
            });
        }

        await using (attempt)
        {
            try
            {
                Assert.Null(AiActivity.Current);
                await activity.DisposeAsync();
                Assert.False(activity.Completion.IsCompleted);
                resume.TrySetResult();
                await body.WaitAsync(TimeSpan.FromSeconds(5), ct);
                await attempt.CancelAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
                await using var fromCallback = Assert.IsType<AiActivity.RetainedWork>(await callback.Task.WaitAsync(TimeSpan.FromSeconds(5), ct));
            }
            finally { resume.TrySetResult(); }
        }
        await activity.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(1, activity.Acknowledgements);
    }

    [Fact]
    public async Task Abandoned_hedge_transfers_its_finalization_work_after_the_original_request_closes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var activity = new Activity();
        HedgeCancellation attempt;
        using (activity.Use()) attempt = new HedgeCancellation(CancellationToken.None);
        var moveNext = Signal();
        var transferred = new TaskCompletionSource<AiActivity.RetainedWork?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = FallbackChatClient.AbandonAsync(moveNext.Task, attempt, new CaptureHedgeFinalization(transferred));
        try
        {
            await activity.DisposeAsync();
            Assert.False(activity.Completion.IsCompleted);
            moveNext.TrySetResult();
            await cleanup.WaitAsync(TimeSpan.FromSeconds(5), ct);
            var queued = Assert.IsType<AiActivity.RetainedWork>(await transferred.Task.WaitAsync(TimeSpan.FromSeconds(5), ct));
            await using (queued)
            {
                Assert.False(activity.Completion.IsCompleted);
            }
        }
        finally
        {
            moveNext.TrySetResult();
            await cleanup.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            if (transferred.Task.IsCompletedSuccessfully && await transferred.Task is { } queued) await queued.DisposeAsync();
        }
        await activity.Completion;
        Assert.Equal(1, activity.Acknowledgements);
    }

    private sealed class CaptureHedgeFinalization(TaskCompletionSource<AiActivity.RetainedWork?> transferred) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            try { transferred.TrySetResult(AiActivity.RetainCurrentWork()); }
            catch (Exception error) { transferred.TrySetException(error); }
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task An_unknown_effect_preserves_a_failed_completion_without_acknowledgement()
    {
        await using var activity = new Activity();
        await using var queued = activity.RetainWork();
        await queued.ReleaseUnconfirmedAsync();
        Assert.False(activity.Completion.IsCompleted);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await activity.DisposeAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await activity.Completion);
        Assert.Equal(1, activity.Unconfirmed);
        Assert.Equal(0, activity.Acknowledgements);
    }

    [Fact]
    public async Task Acknowledgement_is_part_of_completion_and_failure_does_not_report_success()
    {
        var failure = new InvalidOperationException("synthetic ACK failure");
        var activity = new Activity(() => ValueTask.FromException(failure));
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(async () => await activity.DisposeAsync()));
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(async () => await activity.Completion));
        await activity.DisposeAsync(); // a repeated Dispose after a handled error does not mask a later error in application code
        Assert.Same(failure, Assert.Single(activity.Failures));
    }

    [Fact]
    public async Task Concurrent_root_disposal_waits_for_the_single_pending_acknowledgement()
    {
        for (var iteration = 0; iteration < 32; iteration++)
        {
            var start = Signal();
            var entered = Signal();
            var release = Signal();
            var activity = new Activity(async () => { entered.TrySetResult(); await release.Task; });
            var disposing = Enumerable.Range(0, 12).Select(_ => Task.Run(async () =>
            {
                await start.Task;
                await activity.DisposeAsync();
            }, CancellationToken.None)).ToArray();
            try
            {
                start.TrySetResult();
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                Assert.All(disposing, task => Assert.False(task.IsCompleted));
            }
            finally
            {
                release.TrySetResult();
                await Task.WhenAll(disposing).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
                await activity.Completion;
            }
            Assert.Equal(1, activity.Acknowledgements);
        }
    }

    [Fact]
    public async Task Concurrent_cancellation_returns_only_after_the_token_state_is_set()
    {
        for (var iteration = 0; iteration < 64; iteration++)
        {
            var start = Signal();
            var activity = new Activity();
            var requests = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
            {
                await start.Task;
                activity.Cancel();
                return activity.CancellationToken.IsCancellationRequested;
            }, CancellationToken.None)).ToArray();
            try
            {
                start.TrySetResult();
                Assert.All(await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken), requested => Assert.True(requested));
            }
            finally
            {
                start.TrySetResult();
                await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
                await activity.DisposeAsync();
                await activity.Completion.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            }
        }
    }

    [Fact]
    public async Task Ambient_state_restores_the_parent_and_does_not_reopen_a_closed_activity()
    {
        await using var parent = new Activity();
        using (parent.Use())
        {
            await using var child = new Activity();
            using (child.Use())
            {
                Assert.Same(child, AiActivity.Current);
                await child.DisposeAsync();
                Assert.Throws<InvalidOperationException>(child.Retain);
                Assert.Throws<InvalidOperationException>(child.Use);
            }
            Assert.Same(parent, AiActivity.Current);
        }
        Assert.Null(AiActivity.Current);
    }

    [Fact]
    public async Task A_blocked_cancellation_callback_keeps_the_activity_open_without_blocking_other_cancellations()
    {
        var entered = Signal();
        var release = Signal();
        var first = new Activity();
        var second = new Activity();
        var token = first.CancellationToken;
        using var registration = token.Register(() =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            Assert.NotNull(token.WaitHandle);
        });
        try
        {
            first.Cancel();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            second.Cancel();
            Assert.True(second.CancellationToken.IsCancellationRequested);
            await first.DisposeAsync();
            Assert.False(first.Completion.IsCompleted);
            Assert.Equal(0, first.Acknowledgements);
        }
        finally
        {
            release.TrySetResult();
            await first.DisposeAsync();
            await second.DisposeAsync();
            await Task.WhenAll(first.Completion, second.Completion).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        }
        Assert.Equal(1, first.Acknowledgements);
    }

    [Fact]
    public void Invalid_unicode_is_rejected_before_an_owner_can_enter_a_registry()
    {
        Assert.Throws<ArgumentException>(() => new AiActivityOwner("app", "\ud800"));
        Assert.Throws<ArgumentException>(() => new AiActivityOwner("\udc00", "person"));
    }

    [Fact]
    public async Task Nested_flow_still_recognizes_its_active_parent()
    {
        await using var parent = new Activity();
        using (parent.Use())
        {
            await using var child = new Activity(owner: new("other-app", "other-person"));
            using (child.Use())
            {
                Assert.NotEqual(parent.Owner, child.Owner);
                Assert.True(AiActivity.IsInCurrentFlow(parent.Owner));
            }
        }
        Assert.False(AiActivity.IsInCurrentFlow(parent.Owner));
    }

    [Fact]
    public async Task All_throwing_cancellation_callbacks_are_preserved_in_diagnostics()
    {
        var activity = new Activity();
        var first = new InvalidOperationException("synthetic failure 1");
        var second = new InvalidOperationException("synthetic failure 2");
        using var one = activity.CancellationToken.Register(() => throw first);
        using var two = activity.CancellationToken.Register(() => throw second);
        activity.Cancel();
        await activity.DisposeAsync();
        await activity.Completion.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        var errors = activity.Failures.SelectMany<Exception, Exception>(error => error is AggregateException aggregate ? aggregate.Flatten().InnerExceptions : [error]).ToArray();
        Assert.Contains(first, errors);
        Assert.Contains(second, errors);
    }

    [Fact]
    public async Task Throwing_callback_is_observed_and_the_scope_can_still_acknowledge_its_actual_end()
    {
        var activity = new Activity();
        var failure = new InvalidOperationException("synthetic callback error");
        using var registration = activity.CancellationToken.Register(() => throw failure);
        activity.Cancel();
        await activity.DisposeAsync();
        await activity.Completion.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        var error = Assert.IsType<AggregateException>(Assert.Single(activity.Failures));
        Assert.Contains(failure, error.InnerExceptions);
        Assert.Equal(1, activity.Acknowledgements);
    }
}
