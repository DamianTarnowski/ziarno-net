using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.AI;

namespace Ziarno.Pipeline;

/// <summary>
/// State of one model call above the retry layer. The provider passes only HTTP metrics, without content.
/// It emits no MEAI updates, so it changes neither the retry boundary nor the nullable usage of the response.
/// </summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed class ProviderUsageProgress
{
    private readonly string _provider;
    private readonly string _model;
    private readonly UsageReporter? _reporter;
    private static readonly AsyncLocal<ProviderUsageProgress?> Current = new();
    private readonly Lock _gate = new();
    private readonly List<Invocation> _invocations = [];
    private long _nextRequest;
    private long _retried;   // the last request of the attempts that a retry has replaced
    private UsageDetails? _unread;

    internal ProviderUsageProgress(string provider, string model, UsageReporter? reporter = null)
    {
        _reporter = reporter;
        _provider = provider;
        _model = model;
    }

    /// <summary>The last request of the current attempt; 0 when it has not reported any.</summary>
    internal long CurrentRequest { get { lock (_gate) return _nextRequest > _retried ? _nextRequest : 0; } }
    internal string? ProviderModel { get { lock (_gate) return _invocations.SelectMany(value => value.Requests).LastOrDefault(value => value.Model is not null)?.Model; } }

    /// <summary>At least one request was accepted, so there may be usage to settle besides that of the returned response.</summary>
    internal bool HasAccepted { get { lock (_gate) return _invocations.Any(value => value.Requests.Any(request => request.Accepted)); } }

    /// <summary>The returned response took more than one request, and each of them has its own price.</summary>
    internal bool ReturnedSeveral
    {
        get { lock (_gate) return _invocations.LastOrDefault(value => value.Returned)?.Requests.Count(value => value is { Rejected: false, Usage: not null }) > 1; }
    }

    /// <summary>What the requests of the returned response reported, in one sum; null before the response is returned or when they reported nothing.</summary>
    internal UsageDetails? ReturnedUsage
    {
        get
        {
            lock (_gate)
            {
                UsageDetails? sum = null;
                foreach (var request in _invocations.LastOrDefault(value => value.Returned)?.Requests ?? [])
                {
                    if (request is { Rejected: false, Usage: { } usage }) (sum ??= new()).Add(ChatUsageAccounting.Copy(usage));
                }

                return sum;
            }
        }
    }

    internal bool HasReturned { get { lock (_gate) return _invocations.Exists(value => value.Returned); } }

    internal bool HasBilledAttempts { get { lock (_gate) return _invocations.LastOrDefault(i => i.Returned)?.Requests.Exists(r => r.Attempts is not null) == true; } }

    /// <summary>The provider reported the current attempt here itself, so an interruption is not added separately.</summary>
    internal bool CurrentAttemptCounted
    {
        get { lock (_gate) return _invocations.Any(value => value.Requests.Any(request => request.Id > _retried && !request.Rejected)); }
    }

    /// <summary>Like <see cref="CurrentAttemptCounted"/>, for a layer below the settlement that does not have its object.</summary>
    internal static bool AttemptCounted => Current.Value?.CurrentAttemptCounted == true;

    /// <summary>
    /// Usage from an update that came too late for the caller. True when the provider reports the requests of this attempt here itself: then the
    /// usage is already counted, or it adds what a request has not reported yet.
    /// </summary>
    internal static bool TakeLate(UsageDetails? usage)
    {
        if (Current.Value is not { } owner) return false;
        lock (owner._gate)
        {
            var counted = owner._invocations.SelectMany(value => value.Requests).Where(value => value.Id > owner._retried && !value.Rejected).ToList();
            if (counted.Count == 0) return false;
            if (usage is not null && counted.TrueForAll(static value => value.Usage is null)) counted[^1].Update(usage, null, completed: false);
            else if (usage is not null && counted is [{ Usage: { } reported }])
            {
                reported.InputTokenCount ??= usage.InputTokenCount;
                reported.OutputTokenCount ??= usage.OutputTokenCount;
                reported.TotalTokenCount ??= usage.TotalTokenCount;
                reported.CachedInputTokenCount ??= usage.CachedInputTokenCount;
                reported.ReasoningTokenCount ??= usage.ReasoningTokenCount;
            }

            return true;
        }
    }

    /// <summary>
    /// Usage that the provider had sent before the caller stopped reading the stream. It goes to the caller with the end of the response, so
    /// without this note the settlement of a stopped stream would have only an estimate. It is not used when the caller got the usage itself.
    /// </summary>
    public static void StoppedAfter(UsageDetails? received)
    {
        if (Current.Value is { } owner && BilledUsage.Charged(received))
        {
            lock (owner._gate) owner._unread = received;
        }
    }

    internal UsageDetails? Unread { get { lock (_gate) return _unread; } }

    internal IDisposable Enter()
    {
        var previous = Current.Value;
        Current.Value = this;
        return new Restore(previous);
    }

    public static Invocation? BeginInvocation(string provider, string model)
    {
        if (Current.Value is not { } owner || owner._provider != provider || owner._model != model) return null;
        lock (owner._gate)
        {
            var invocation = new Invocation(owner);
            owner._invocations.Add(invocation);
            return invocation;
        }
    }

    /// <summary>
    /// Usage attached to the error of an attempt that a retry replaces: of the whole response, or received before the stream broke. A provider
    /// that reports to the progress itself attaches nothing, so no attempt is counted twice. After a timeout without any usage the request may
    /// still be running at the provider, so its input is charged from the estimate, as when no retry follows.
    /// </summary>
    internal static void AddRetried(Exception error)
    {
        var (billed, received, answered) = BilledUsage.TakeAll(error);
        if (answered) ModelTransportObservation.MarkAnswered();
        if (Current.Value is not { } owner) return;
        if ((billed ?? received) is { } usage)
        {
            BeginInvocation(owner._provider, owner._model)!.BeginHttp().Update(usage, null, completed: billed is not null);
        }
        else if ((error is LlmException { Kind: LlmErrorKind.Timeout } || ModelTransportObservation.LastLiteLlmMayBeCharged)
            && !owner.AcceptUnanswered() && !owner.CurrentAttemptCounted)
        {
            BeginInvocation(owner._provider, owner._model)!.BeginHttp().Accept();
        }

        lock (owner._gate)
        {
            owner._retried = owner._nextRequest;
            owner._unread = null;
        }
    }

    /// <summary>A request of the current attempt that the provider itself reported here, without any answer so far, may be charged.</summary>
    private bool AcceptUnanswered()
    {
        lock (_gate)
        {
            var open = _invocations.SelectMany(value => value.Requests).LastOrDefault(value => value.Id > _retried && value is { Accepted: false, Rejected: false });
            open?.Accept();
            return open is not null;
        }
    }

    internal ChatAccounting? FailedUsage(ModelRoute route, long estimatedInput, long reservedOutput, long estimatedOutput,
        long sampledRequest, bool previousOnly, bool useConfiguredPricing = false)
    {
        List<Snapshot> snapshots;
        lock (_gate)
        {
            if (!_invocations.Any(value => value.Requests.Any(request => request.Accepted))) return null;
            var returned = previousOnly ? _invocations.LastOrDefault(value => value.Returned) : null;
            snapshots = _invocations.Where(value => value != returned)
                .SelectMany(value => value.Requests).Where(value => !value.Rejected)
                .SelectMany(Snapshots).ToList();
        }
        ChatAccounting? result = null;
        foreach (var snapshot in snapshots)
        {
            // Only the current HTTP request may use the sample of unfinished output. Earlier segments have their own usage.
            var output = snapshot.Completed ? reservedOutput
                : snapshot.Id == sampledRequest ? estimatedOutput : 0;
            if (!snapshot.Completed)
            {
                // Even a counter from message_delta does not end the HTTP request. It is a lower bound, not proof of the full output.
                const string key = "ziarno.internal.chat_known_output_tokens";
                ChatUsageAccounting.SplitTotal(snapshot.Usage, estimatedInput);
                var known = Math.Max(snapshot.Usage.OutputTokenCount ?? 0, snapshot.Usage.AdditionalCounts?.GetValueOrDefault(key) ?? 0);
                if (known > 0) (snapshot.Usage.AdditionalCounts ??= [])[key] = known;
                snapshot.Usage.OutputTokenCount = null;
                snapshot.Usage.TotalTokenCount = null;
            }
            var part = ResolveAttempt(route, snapshot, estimatedInput, output, useConfiguredPricing);
            result = result is { } prior ? Combine(prior, part) : part;
        }
        return result;
    }

    /// <summary>
    /// A returned response that took several requests (a turn continued after <c>pause_turn</c>), priced request by request: the long-context
    /// threshold applies to one request, so their sum must not be compared with it. A request without its counters gets the estimate of a call of
    /// its own, because in the sum (<paramref name="whole"/>) the counters of the other requests hide it. Null for a single request.
    /// </summary>
    internal ChatAccounting? Returned(ModelRoute route, ChatAccounting whole, long estimatedInput, long expectedOutput, bool useConfiguredPricing)
    {
        List<Snapshot> requests;
        lock (_gate)
        {
            requests = [.. (_invocations.LastOrDefault(value => value.Returned)?.Requests ?? [])
                .Where(value => value is { Rejected: false, Usage: not null }).SelectMany(Snapshots)];
        }

        if (requests.Count == 0 || (requests.Count == 1 && requests[0].BilledModel is null)) return null;
        var parts = requests.ConvertAll(r => ResolveAttempt(route, r, estimatedInput, expectedOutput, useConfiguredPricing));
        if (requests.Exists(static r => r.BilledModel is not null)) return parts.Aggregate(Combine);
        if (parts.TrueForAll(static part => part.Source == UsageTokenSource.Provider)) return Together();

        if (ChatUsageAccounting.Applies(route)) return parts.Aggregate(Combine);

        // An application's own provider: the missing output is estimated from the text of the whole answer, which cannot be divided between the
        // requests. What they do not tell goes to the last one without the counter, and the input of each keeps its own price.
        parts = requests.ConvertAll(r => ChatUsageAccounting.Resolve(route, r.Usage, 0, 0, useConfiguredPricing));
        if (parts.Exists(static part => part is { InputConfirmed: false } or { Input: <= 0 })) return null;
        var known = parts.Aggregate(0L, static (sum, part) => Sum(sum, part.Output));
        var open = requests.FindLastIndex(static r => r.Usage is { OutputTokenCount: null, TotalTokenCount: null });
        if (open < 0 && whole.Output > known) return null;
        if (open >= 0 && (whole.Output > known ? whole.Output : expectedOutput) - known is > 0 and var missing)
        {
            parts[open] = ChatUsageAccounting.Resolve(route, requests[open].Usage, 0, Sum(parts[open].Output, missing), useConfiguredPricing);
        }

        return Together();

        // The sum of the counters hides one that a single request did not report, so the parts may know more than the whole.
        ChatAccounting Together()
        {
            var sum = parts.Aggregate(Combine);
            return sum.Input == whole.Input && sum.Output == whole.Output ? whole with { Cost = sum.Cost } : sum;
        }
    }

    internal static ChatAccounting Combine(ChatAccounting left, ChatAccounting right)
    {
        var input = Sum(left.Input, right.Input);
        var cached = Sum(left.Cached, right.Cached);
        var written = Sum(left.Written, right.Written);
        var written1h = Math.Min(Sum(left.CacheWrite1h, right.CacheWrite1h), written);
        var output = Sum(left.Output, right.Output);
        var reasoning = Sum(left.Reasoning, right.Reasoning);
        var source = left.Source == right.Source ? left.Source : UsageTokenSource.Mixed;
        decimal? cost = left.Cost is { } a && right.Cost is { } b ? checked(a + b) : null;
        var usage = new UsageDetails { InputTokenCount = input, CachedInputTokenCount = cached, OutputTokenCount = output, ReasoningTokenCount = reasoning };
        if (written > 0) (usage.AdditionalCounts ??= [])[ZiarnoKeys.CacheWriteTokens] = written;
        if (written1h > 0) (usage.AdditionalCounts ??= [])[ZiarnoKeys.CacheWrite1hTokens] = written1h;
        return new(left.Model, left.Provider, input, cached, written, output, reasoning, source, cost, left.Currency ?? right.Currency, false, usage);
    }

    private static long Sum(long left, long right) => right > long.MaxValue - left ? long.MaxValue : left + right;

    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public sealed class Invocation
    {
        private readonly ProviderUsageProgress _owner;
        internal Invocation(ProviderUsageProgress owner) => _owner = owner;
        internal List<Request> Requests { get; } = [];
        internal bool Returned { get; private set; }
        public Request BeginHttp()
        {
            lock (_owner._gate)
            {
                var value = new Request(_owner, ++_owner._nextRequest);
                Requests.Add(value);
                return value;
            }
        }
        public void Return() { lock (_owner._gate) Returned = true; }
    }

    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public sealed class Request
    {
        private readonly ProviderUsageProgress _owner;
        internal Request(ProviderUsageProgress owner, long id) { _owner = owner; Id = id; }
        internal long Id { get; }
        internal UsageDetails? Usage { get; private set; }
        internal string? Model { get; private set; }
        internal bool Completed { get; private set; }
        internal bool Accepted { get; private set; }
        internal bool Rejected { get; private set; }
        public void Accept() { lock (_owner._gate) Accepted = true; }
        public void Reject() { lock (_owner._gate) Rejected = true; }
        internal (string Model, UsageDetails Usage)[]? Attempts { get; private set; }

        /// <summary>
        /// The billed attempts of one request, in order, including the serving model. Each update replaces the previous snapshot.
        /// Only the last attempt may still be in progress. The provider has already excluded any unbilled refusals.
        /// </summary>
        public void UpdateBilledAttempts(IReadOnlyList<(string Model, UsageDetails Usage)> attempts, bool completed)
        {
            ArgumentNullException.ThrowIfNull(attempts);
            if (attempts.Count == 0) throw new ArgumentException("An attempt is required.", nameof(attempts));
            var copy = new (string Model, UsageDetails Usage)[attempts.Count];
            for (var i = 0; i < copy.Length; i++)
            {
                var (model, usage) = attempts[i];
                ArgumentException.ThrowIfNullOrWhiteSpace(model);
                ArgumentNullException.ThrowIfNull(usage);
                copy[i] = (model, ChatUsageAccounting.Copy(usage));
            }
            if (completed) ModelTransportObservation.MarkAnswered();
            lock (_owner._gate)
            {
                Attempts = copy;
                (Model, Usage) = copy[^1];
                Accepted = true;
                Completed |= completed;
            }
        }

        public void Update(UsageDetails usage, string? model, bool completed)
        {
            if (completed) ModelTransportObservation.MarkAnswered();
            lock (_owner._gate)
            {
                var copy = ChatUsageAccounting.Copy(usage);
                if (Usage is { } previous)
                {
                    Floor(copy, previous, "ziarno.internal.chat_known_input_tokens", previous.InputTokenCount, copy.InputTokenCount);
                    Floor(copy, previous, "ziarno.internal.chat_known_output_tokens", previous.OutputTokenCount, copy.OutputTokenCount);
                    Floor(copy, previous, "ziarno.internal.chat_known_cached_input_tokens", previous.CachedInputTokenCount, copy.CachedInputTokenCount);
                    Floor(copy, previous, "ziarno.internal.chat_known_cache_write_tokens", ModelPricing.CacheWriteTokens(previous), ModelPricing.CacheWriteTokens(copy));
                    Floor(copy, previous, "ziarno.internal.chat_known_cache_write_1h_tokens", ModelPricing.CacheWrite1hTokens(previous), ModelPricing.CacheWrite1hTokens(copy));
                }
                Usage = copy;
                Accepted = true;
                Model = model ?? Model;
                Completed |= completed;
            }
        }
        private static void Floor(UsageDetails next, UsageDetails previous, string key, long? before, long? after)
        {
            var known = Math.Max(before ?? 0, previous.AdditionalCounts?.GetValueOrDefault(key) ?? 0);
            if (known > (after ?? 0)) (next.AdditionalCounts ??= [])[key] = Math.Max(known, next.AdditionalCounts?.GetValueOrDefault(key) ?? 0);
        }
    }

    private ChatAccounting ResolveAttempt(ModelRoute route, Snapshot snapshot, long estimatedInput, long expectedOutput, bool useConfiguredPricing)
    {
        var charge = ChatUsageAccounting.Resolve(route, snapshot.Usage, estimatedInput, expectedOutput, useConfiguredPricing);
        return snapshot.BilledModel is { } id && _reporter is not null
            ? charge with { Cost = _reporter.CostForBilledModel(route, id, charge) }
            : charge;
    }

    private static IEnumerable<Snapshot> Snapshots(Request request)
    {
        if (request.Attempts is not { } attempts)
        {
            yield return new Snapshot(request.Id, request.Completed, ChatUsageAccounting.Copy(request.Usage), null);
            yield break;
        }

        for (var i = 0; i < attempts.Length; i++)
        {
            var (model, usage) = attempts[i];
            yield return new Snapshot(request.Id, i < attempts.Length - 1 || request.Completed, ChatUsageAccounting.Copy(usage), model);
        }
    }

    private sealed record Snapshot(long Id, bool Completed, UsageDetails Usage, string? BilledModel);
    private sealed class Restore(ProviderUsageProgress? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}
