using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Ziarno.Pipeline;

/// <summary>Transport attempts and the assignment of unreported attempts to existing records, without request content.</summary>
internal static class ModelTransportObservation
{
    internal const string MetadataKey = "ziarno.internal.model_transport_attempts";
    internal const string LiteLlmKey = "ziarno.internal.litellm_calls";
    private static readonly AsyncLocal<Counter?> ActiveCounter = new();
    private static readonly AsyncLocal<Round?> ActiveRound = new();

    internal static Round NewRound(CancellationToken cancellationToken = default) => new(cancellationToken);
    internal static Counter Start(bool supported, Providers.LiteLlmPinnedRequest? pin = null) => new(supported, ActiveRound.Value, pin);
    internal static void Attempt() => ActiveCounter.Value?.Attempt();
    internal static Providers.LiteLlmPinnedRequest? CurrentPin => ActiveCounter.Value?.Pin;
    internal static Counter? CurrentCounter => ActiveCounter.Value;
    internal static LiteLlmObservation? StartLiteLlmCall(Providers.LiteLlmPinnedRequest.Receipt? receipt = null,
        LiteLlmModelPin? verifiedDeployment = null, string? dataClass = null,
        Audit.AiPublishedKnowledge? publishedKnowledge = null) =>
        ActiveCounter.Value?.StartLiteLlmCall(receipt, verifiedDeployment, dataClass, publishedKnowledge);
    internal static void MarkLiteLlmOutcomeUnknown() => ActiveCounter.Value?.MarkLiteLlmOutcomeUnknown();

    /// <summary>The whole body has arrived, so the request has ended, whatever the caller makes of the answer.</summary>
    internal static void MarkResponseRead(HttpResponseMessage response) => ActiveCounter.Value?.MarkResponseRead(response);

    /// <summary>The provider ended the answer to the last accepted request (a stream may stay unread after its closing event).</summary>
    internal static void MarkAnswered() => ActiveCounter.Value?.MarkAnswered();

    /// <inheritdoc cref="Counter.LastLiteLlmMayBeCharged"/>
    internal static bool LastLiteLlmMayBeCharged => ActiveCounter.Value?.LastLiteLlmMayBeCharged == true;

    internal static long? Read(AdditionalPropertiesDictionary? properties) =>
        properties?.TryGetValue(MetadataKey, out var raw) == true && raw is long value && value >= 0 ? value : null;

    internal static IReadOnlyList<LiteLlmCall>? ReadLiteLlm(AdditionalPropertiesDictionary? properties) =>
        properties?.TryGetValue(LiteLlmKey, out var value) == true ? value as IReadOnlyList<LiteLlmCall> : null;

    internal static LlmUsageRecord AttributeCurrent(LlmUsageRecord record, long? owned) =>
        ActiveRound.Value?.Attribute(record, owned, final: false) ?? record with { ModelTransportAttempts = owned };

    internal sealed class LiteLlmObservation(Counter counter, int slot)
    {
        internal void Accept(HttpResponseMessage response) => counter.AcceptLiteLlm(slot, response);
        internal void MarkOutcomeUnknown() => counter.MarkLiteLlmOutcomeUnknown(slot);
    }

    private static long? Add(long? left, long? right) =>
        left is long a && right is long b && a >= 0 && b >= 0 && a <= long.MaxValue - b ? a + b : null;

    internal sealed class Round(CancellationToken cancellationToken)
    {
        private readonly Lock _gate = new();
        private long? _pending = 0;
        private List<LiteLlmCall>? _pendingLiteLlm;
        private int _active;
        private bool _seen;

        internal IDisposable Enter()
        {
            var restore = new Restore(ActiveRound.Value, ActiveCounter.Value);
            ActiveRound.Value = this;
            ActiveCounter.Value = null;
            return restore;
        }

        internal void Started() { lock (_gate) { _active++; _seen = true; } }
        internal void Finished() { lock (_gate) _active--; }
        internal void FinishedUnreported(long? attempts, IReadOnlyList<LiteLlmCall>? liteLlm)
        {
            lock (_gate)
            {
                _pending = Add(_pending, attempts);
                if (liteLlm is not null) (_pendingLiteLlm ??= []).AddRange(liteLlm);
                _active--;
            }
        }

        internal LlmUsageRecord Attribute(LlmUsageRecord record, long? owned, bool final = true)
        {
            lock (_gate)
            {
                // The final record of a round covers the remainder, so an unknown outcome of a live candidate means null.
                // A separate abandoned record has a closed scope; the exception is cancellation of the whole round, after which there may be no remainder record.
                var incomplete = _active > 0 && (final || cancellationToken.IsCancellationRequested);
                var total = _seen && !incomplete ? Add(owned, _pending) : null;
                _pending = 0;
                var liteLlm = _pendingLiteLlm is null ? record.LiteLlmCalls
                    : record.LiteLlmCalls is null ? _pendingLiteLlm.ToArray()
                    : [.. _pendingLiteLlm, .. record.LiteLlmCalls];
                _pendingLiteLlm = null;
                return record with { ModelTransportAttempts = total, LiteLlmCalls = liteLlm };
            }
        }
    }

    internal sealed class Counter(bool supported, Round? round, Providers.LiteLlmPinnedRequest? pin) : IDisposable
    {
        private long _attempts;
        private bool _invoked;
        private bool _finished;
        private bool _assigned;
        private bool _disposed;
        private volatile bool _overflow;
        private readonly Lock _liteLlmGate = new();
        private List<LiteLlmCall>? _liteLlm;
        private List<(IAsyncDisposable Permit, HttpResponseMessage Response, bool Read)>? _switchPermits;
        private HttpResponseMessage? _lastPermitted;
        internal bool HasLiteLlm { get { lock (_liteLlmGate) return _liteLlm is not null; } }
        internal bool HasAcceptedLiteLlm { get { lock (_liteLlmGate) return _liteLlm?.Any(call => call.StatusCode is >= 200 and < 300) == true; } }
        internal bool HasUnknownLiteLlm { get { lock (_liteLlmGate) return _liteLlm?.Any(call => call.OutcomeUnknown) == true; } }
        /// <summary>The gateway accepted the last request, or its outcome is unknown.</summary>
        internal bool LastLiteLlmMayBeCharged
        {
            get { lock (_liteLlmGate) return _liteLlm is [.., { StatusCode: >= 200 and < 300 } or { OutcomeUnknown: true }]; }
        }
        private readonly Round? _round = Register(round);
        internal Providers.LiteLlmPinnedRequest? Pin { get; } = pin;

        private static Round? Register(Round? value) { value?.Started(); return value; }
        internal long? Value => !_invoked ? 0 : supported && !_overflow ? Interlocked.Read(ref _attempts) : null;

        internal IDisposable Enter()
        {
            _invoked = true;
            var restore = new CounterRestore(ActiveCounter.Value);
            ActiveCounter.Value = this;
            return restore;
        }

        internal void Attempt()
        {
            if (Interlocked.Increment(ref _attempts) < 0) _overflow = true;
        }

        internal LiteLlmObservation StartLiteLlmCall(Providers.LiteLlmPinnedRequest.Receipt? receipt,
            LiteLlmModelPin? verifiedDeployment, string? dataClass, Audit.AiPublishedKnowledge? publishedKnowledge)
        {
            lock (_liteLlmGate)
            {
                var calls = _liteLlm ??= [];
                var slot = calls.Count;
                var started = LiteLlmCall.Start(receipt) with { PublishedKnowledge = publishedKnowledge };
                if (verifiedDeployment is not null)
                {
                    started = started with
                    {
                        DataClass = dataClass,
                        PinnedModelRevision = verifiedDeployment.ModelRevision,
                        PinnedConfigurationRevision = verifiedDeployment.ConfigurationRevision,
                    };
                }
                calls.Add(started);
                return new(this, slot);
            }
        }

        internal void AcceptLiteLlm(int slot, HttpResponseMessage response)
        {
            lock (_liteLlmGate)
                _liteLlm![slot] = _liteLlm[slot].Accept(response);
        }

        internal void MarkLiteLlmOutcomeUnknown(int slot)
        {
            lock (_liteLlmGate)
                _liteLlm![slot] = _liteLlm[slot] with { OutcomeUnknown = true };
        }

        internal void MarkLiteLlmOutcomeUnknown()
        {
            lock (_liteLlmGate)
            {
                if (_liteLlm is { Count: > 0 } calls)
                    calls[^1] = calls[^1] with { OutcomeUnknown = true };
            }
        }

        internal decimal? ResolveLiteLlmCost(UsageDetails? usage, ModelPricing? tariff, bool streaming)
        {
            lock (_liteLlmGate)
            {
                if (_liteLlm is not [var call] || call.StatusCode is not (>= 200 and < 300))
                {
                    return null;
                }

                var rawCost = streaming && usage?.AdditionalCounts?.TryGetValue(ZiarnoKeys.ProviderCostNanos, out var nanos) == true && nanos >= 0
                    ? (decimal?)nanos / 1_000_000_000m : null;
                var observed = streaming ? rawCost : call.HeaderCostUsd;
                var usd = tariff is null || string.Equals(tariff.Currency, "USD", StringComparison.OrdinalIgnoreCase);
                var use = usd && (observed is > 0 || (observed == 0 && tariff?.HasZeroTextRates == true)) ? observed : null;
                _liteLlm[0] = call with { TerminalCostUsd = rawCost, UsedCostUsd = use };
                return use;
            }
        }

        internal void TrackSwitchPermit(IAsyncDisposable permit, HttpResponseMessage response)
        {
            lock (_liteLlmGate)
            {
                (_switchPermits ??= []).Add((permit, response, false));
                _lastPermitted = response;
            }
        }

        internal void MarkResponseRead(HttpResponseMessage response)
        {
            lock (_liteLlmGate)
            {
                for (var i = 0; i < _switchPermits?.Count; i++)
                {
                    if (ReferenceEquals(_switchPermits[i].Response, response)) _switchPermits[i] = _switchPermits[i] with { Read = true };
                }
            }
        }

        /// <summary>Of the last accepted request; when its admission is closed already, those of the earlier attempts stay as they are.</summary>
        internal void MarkAnswered()
        {
            if (_lastPermitted is { } last) MarkResponseRead(last);
        }

        internal async ValueTask CompleteSwitchPermitAsync(IAsyncDisposable permit, ILogger? logger)
        {
            try
            {
                await permit.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                logger?.LogWarning(LoggedException.From(error), "The AI switch admission was not closed.");
            }
        }

        /// <summary>
        /// Closes the admissions of the accepted requests whose answer was read to the end. The others, also those of an attempt that a successful
        /// retry replaced, may still be running at the provider and stay open for reconciliation.
        /// </summary>
        internal async ValueTask CompleteSwitchPermitsAsync(ILogger logger)
        {
            (IAsyncDisposable Permit, HttpResponseMessage Response, bool Read)[] permits;
            lock (_liteLlmGate)
            {
                permits = _switchPermits?.Where(value => value.Read).ToArray() ?? [];
                _switchPermits?.RemoveAll(value => value.Read);
            }

            foreach (var (permit, _, _) in permits)
                await CompleteSwitchPermitAsync(permit, logger).ConfigureAwait(false);
        }

        private LiteLlmCall[]? Snapshot() { lock (_liteLlmGate) return _liteLlm?.ToArray(); }

        private void Finish()
        {
            if (_finished) return;
            _finished = true;
            _round?.Finished();
        }

        internal void Transfer(AdditionalPropertiesDictionary properties)
        {
            if (_assigned) throw new InvalidOperationException("The transport attempts have already been assigned.");
            Finish();
            _assigned = true;
            properties[MetadataKey] = Value;
            if (Snapshot() is { } calls) properties[LiteLlmKey] = calls;
        }

        internal LlmUsageRecord Attribute(LlmUsageRecord record)
        {
            if (_assigned) throw new InvalidOperationException("The transport attempts have already been assigned.");
            Finish();
            _assigned = true;
            record = record with { LiteLlmCalls = Snapshot() };
            return _round?.Attribute(record, Value, final: false) ?? record with { ModelTransportAttempts = Value };
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (!_finished)
            {
                // Ending and handing over the remaining attempts is atomic with respect to the records of other candidates.
                _finished = true;
                _round?.FinishedUnreported(Value, Snapshot());
            }
        }
    }

    private sealed class Restore(Round? round, Counter? counter) : IDisposable
    {
        public void Dispose() { ActiveRound.Value = round; ActiveCounter.Value = counter; }
    }

    private sealed class CounterRestore(Counter? counter) : IDisposable
    {
        public void Dispose() => ActiveCounter.Value = counter;
    }
}
