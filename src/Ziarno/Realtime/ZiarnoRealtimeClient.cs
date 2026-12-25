using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Ziarno.Budgets;
using Ziarno.Pipeline;

namespace Ziarno;

/// <summary>
/// Client of a voice task: establishes a session on the first working model of the task (failover only while establishing: connection
/// refused, configuration rejected, no answer within the timeout), sharing model health with chat. A conversation interrupted midway is
/// taken over by the next model when the caller gives a <see cref="RealtimeContinuation"/>. The session has the cost of every response and
/// transcription in usage records, time and cost limits, the tenant's budget and an OpenTelemetry trace.
/// </summary>
internal sealed partial class ZiarnoRealtimeClient(
    RealtimeTaskRoute route,
    Func<RealtimeModelRoute, IRealtimeClient> providerClient,
    ModelHealth health,
    IReadOnlyDictionary<string, string> missingCredentials,
    UsageReporter reporter,
    ILlmBudget? budget,
    BudgetSubject? defaultPayer,
    bool requirePayer,
    TimeSpan connectTimeout,
    bool telemetry,
    TimeProvider time,
    ILogger logger) : IRealtimeClient
{
    public async Task<IRealtimeClientSession> CreateSessionAsync(RealtimeSessionOptions? options = null, CancellationToken cancellationToken = default)
    {
        var payer = LlmBudget.Subject ?? defaultPayer;
        var callId = (options as ZiarnoRealtimeSessionOptions)?.CallId;
        var candidates = route.Candidates;
        if (!string.IsNullOrWhiteSpace(callId))
        {
            // Sideband channel: the call exists at one model, so there is no failover; another model does not know this conversation.
            var alias = (options as ZiarnoRealtimeSessionOptions)?.CallModel;
            var owner = alias is null ? route.Primary : route.Candidates.FirstOrDefault(c => string.Equals(c.ModelAlias, alias, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Ziarno: model '{alias}' does not belong to voice task '{route.Task}' — the sideband channel connects to the model of the call.");
            candidates = [owner];
        }

        cancellationToken.ThrowIfCancellationRequested();
        var continuation = string.IsNullOrWhiteSpace(callId) ? (options as ZiarnoRealtimeSessionOptions)?.Continuation : null;
        if (continuation is not null)
        {
            var previous = continuation.Previous;
            if (continuation.Failure is { } failure)
            {
                health.Failure(previous.Model, failure);
            }

            if (ZiarnoRealtimeSession.FinishedBeforeReconnect(route, previous, options, time, logger) is { } finished)
            {
                return finished;
            }
        }

        var configured = candidates.Where(c => !missingCredentials.ContainsKey(c.Provider)).ToList();
        if (configured.Count == 0)
        {
            var first = candidates[0];
            throw new LlmException(
                LlmErrorKind.Unauthorized,
                $"Ziarno: voice task '{route.Task}' has no model with provider credentials ({missingCredentials[first.Provider]}).",
                first.Provider,
                first.ModelId)
            {
                ModelAlias = first.ModelAlias,
            };
        }

        if (continuation is not null)
        {
            var previous = continuation.Previous;
            // The cost of a conversation is one sum, so a model that costs in another currency, also by its transcription, cannot take it over.
            configured = configured.Where(c => !string.Equals(c.ModelAlias, previous.Model, StringComparison.OrdinalIgnoreCase)
                && !continuation.ExcludedModels.Contains(c.ModelAlias, StringComparer.OrdinalIgnoreCase)
                && (previous.Currency is null || BudgetGuard.VoiceCurrencies(c).All(currency => string.Equals(currency, previous.Currency, StringComparison.OrdinalIgnoreCase)))).ToList();
            if (configured.Count == 0)
            {
                throw new LlmException(
                    LlmErrorKind.Unavailable,
                    $"Ziarno: voice task '{route.Task}' has no other model that could take over the conversation.",
                    previous.Provider,
                    previous.ProviderModelId)
                {
                    ModelAlias = previous.Model,
                };
            }
        }

        // The same order as in chat: models skipped by the circuit breaker go last (with no other option they are still tried).
        var order = health.Order(configured, static c => c.ModelAlias);
        LlmException? last = null;
        foreach (var candidate in order)
        {
            var merged = RealtimeCatalog.Merge(route, candidate, options);
            if (route.MaxSessionCost is not null)
            {
                BudgetGuard.VoiceCurrency(route.Task, candidate);   // the limit adds the costs also without a budget
            }

            // The budget is checked before connecting: a tenant over its limit does not open a paid conversation. The zero reservation lasts until
            // the first response; it is then settled with the cost and replaced with the next one (the limit is enforced between responses). Every
            // model has its own, because a fallback may be priced in another currency.
            var reservation = budget is null ? null : await BudgetGuard.ReserveVoiceAsync(
                budget, payer, requirePayer, "Voice session", route.Task, candidate, cancellationToken).ConfigureAwait(false);
            var started = time.GetTimestamp();
            try
            {
                var session = await ConnectAsync(candidate, merged, cancellationToken).ConfigureAwait(false);
                health.Success(candidate.ModelAlias);
                LogConnected(logger, route.Task, candidate.ModelAlias, (long)time.GetElapsedTime(started).TotalMilliseconds);
                var wrapped = new ZiarnoRealtimeSession(
                    session, route, candidate, options, reporter, budget, payer, reservation, telemetry, time, logger);
                reservation = null; // owned by the session from here on
                if (continuation is not null) await wrapped.CloseIfLimitReachedAsync().ConfigureAwait(false);
                return wrapped;
            }
            catch (LlmException ex) when (!cancellationToken.IsCancellationRequested
                && ex is not { Kind: LlmErrorKind.BudgetExceeded, ProviderCode: LlmException.TransportAttemptLimitCode }
                && ex is not { Kind: LlmErrorKind.InvalidRequest, ProviderCode: LlmException.PrivateNetworkBlockedCode })
            {
                ex.FillModel(candidate.ModelAlias, candidate.Provider, candidate.ModelId);   // the error names the model
                health.Failure(candidate.ModelAlias, ex);
                LogConnectFailed(logger, route.Task, candidate.ModelAlias, ex.Kind, ex.Message);
                last = ex;
            }
            finally
            {
                if (reservation is not null)
                {
                    await BudgetGuard.SettleAsync(budget!, reservation, 0m, logger).ConfigureAwait(false);
                }
            }
        }

        throw last!;
    }

    private async Task<IRealtimeClientSession> ConnectAsync(RealtimeModelRoute candidate, ZiarnoRealtimeSessionOptions options, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(connectTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            return await providerClient(candidate).CreateSessionAsync(options, linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.Net.WebSockets.WebSocketException or HttpRequestException or IOException)
        {
            // Aborting a connection with a token may surface as WebSocketException/IOException; which token fired decides.
            cancellationToken.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested)
            {
                throw new LlmException(
                    LlmErrorKind.Timeout,
                    $"{candidate.Provider} ({candidate.ModelId}): the voice session was not established within {connectTimeout.TotalSeconds:0} s.",
                    candidate.Provider,
                    candidate.ModelId,
                    innerException: ex);
            }

            throw new LlmException(
                LlmErrorKind.Unavailable,
                $"{candidate.Provider} ({candidate.ModelId}): voice connection failed: {ex.Message}",
                candidate.Provider,
                candidate.ModelId,
                innerException: ex);
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this
        : serviceKey is null && serviceType == typeof(RealtimeTaskRoute) ? route
        : null;

    public void Dispose()
    {
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Realtime {Task} → {Model}: session established in {Ms} ms")]
    private static partial void LogConnected(ILogger logger, string task, string model, long ms);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Realtime {Task} → {Model}: session not established ({Kind}: {Error}) — trying the next model")]
    private static partial void LogConnectFailed(ILogger logger, string task, string model, LlmErrorKind kind, string error);
}

/// <summary>A session with costs, limits, budget and trace, on top of the provider's session.</summary>
internal sealed partial class ZiarnoRealtimeSession : IRealtimeClientSession
{
    private readonly IRealtimeClientSession _inner;
    private readonly RealtimeTaskRoute _route;
    private readonly RealtimeModelRoute _candidate;
    private const int MaxKeptUpdates = 16;

    // Options from code: from the start, and then after every sent change that the provider did not refuse. The next change goes on top of the last one.
    private readonly List<(string? Update, RealtimeSessionOptions? Code)> _codeOptions;
    private readonly SemaphoreSlim _updating = new(1, 1);
    private readonly UsageReporter _reporter;
    private readonly ILlmBudget? _budget;
    private readonly BudgetSubject? _payer;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly RealtimeSessionInfo _info;
    private readonly (decimal Cost, int Responses, int Turns, long Input, long Output) _carried;   // the earlier part of the conversation, included in _info
    private readonly CancellationTokenSource _deadline;
    private readonly CancellationTokenRegistration _deadlineRegistration;
    private readonly Activity? _activity;
    private readonly bool _telemetry;
    private BudgetReservation? _reservation;   // taken with Interlocked.Exchange: whoever takes it settles it
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);   // the provider session has closed, see CloseAsync
    private int _closing;
    private RealtimeSessionEndedMessage? _end;   // why Ziarno ended the session; set once

    /// <summary>Details of the budget that ended the session; they go to <see cref="RealtimeSessionEndedMessage.Budget"/>.</summary>
    private BudgetExceededDetails? _budgetExceeded;
    private long _responseStarted;
    private bool _awaitingUsage;
    private string? _startedResponse = "";   // id of the last response whose start was handed over; null when it had none
    private int _disposed;
    private RealtimeServerMessage? _settled;   // the end of a response settled ahead of its calls and not handed over yet
    private bool _settledLate;   // the session had already ended by then, so the calls of that response must not run
    private int _readers;   // open message streams; whoever ends last settles the rest of a closed session
    private int _finished;
    private decimal _owed;   // cost after the end of the session, settled together in FinishAsync

    /// <summary>
    /// A limit has ended the session or the application has closed it. Read from those two facts and not kept as a third one, so nobody can see
    /// an ended session without its reason.
    /// </summary>
    private bool Ended => Volatile.Read(ref _end) is not null || Volatile.Read(ref _disposed) == 1;

    public ZiarnoRealtimeSession(
        IRealtimeClientSession inner,
        RealtimeTaskRoute route,
        RealtimeModelRoute candidate,
        RealtimeSessionOptions? codeOptions,
        UsageReporter reporter,
        ILlmBudget? budget,
        BudgetSubject? payer,
        BudgetReservation? reservation,
        bool telemetry,
        TimeProvider time,
        ILogger logger)
    {
        _inner = inner;
        _route = route;
        _candidate = candidate;
        _codeOptions = [(null, codeOptions)];
        _reporter = reporter;
        _budget = budget;
        _payer = payer;
        _reservation = reservation;
        _telemetry = telemetry;
        _time = time;
        _logger = logger;
        var callId = (codeOptions as ZiarnoRealtimeSessionOptions)?.CallId;
        var before = string.IsNullOrWhiteSpace(callId) ? (codeOptions as ZiarnoRealtimeSessionOptions)?.Continuation?.Previous : null;
        var now = time.GetUtcNow();
        _info = new RealtimeSessionInfo(
            route.Task, candidate.ModelAlias, candidate.Provider, candidate.ModelId,
            BudgetGuard.VoiceCurrencies(candidate).FirstOrDefault() ?? before?.Currency ?? candidate.Pricing?.Currency ?? candidate.TranscriptionPricing?.Currency,
            before?.StartedAt ?? now)
        {
            CallId = callId,

            // The operation at the time of establishing, like the payer: session records carry it regardless of the flow that reads the stream.
            AiOperation = AiOperationScope.Current,
        };
        if (before is not null)
        {
            _info.Continue(before);
            _carried = (_info.Cost, _info.Responses, _info.Turns, _info.InputTokens, _info.OutputTokens);
        }

        var left = TimeSpan.FromSeconds(route.MaxSessionSeconds) - (now - _info.StartedAt);
        _deadline = route.MaxSessionSeconds > 0
            ? new CancellationTokenSource(left > TimeSpan.Zero ? left : TimeSpan.Zero, time)
            : new CancellationTokenSource();
        _responseStarted = time.GetTimestamp();
        if (telemetry)
        {
            // Trace of the whole session; the flow's current activity goes back to the previous one, so that the application's further work is not
            // attached under the session.
            var previous = Activity.Current;
            _activity = ZiarnoTelemetry.StartCall("realtime", candidate.Provider, candidate.ModelId);
            _activity?.SetTag("ziarno.task", route.Task);
            _activity?.SetTag("ziarno.model", candidate.ModelAlias);
            if (_info.CallId is { } call)
            {
                _activity?.SetTag("ziarno.realtime.call_id", call);
            }

            Activity.Current = previous;
        }

        if (route.MaxSessionSeconds > 0)
        {
            // The limit must hold also when nobody is reading the stream: an open provider connection keeps generating and costing.
            _deadlineRegistration = _deadline.Token.UnsafeRegister(static session => _ = ((ZiarnoRealtimeSession)session!).EndOnDeadlineAsync(), this);
        }
    }

    private static (RealtimeEndReason Reason, string Detail)? ConversationLimit(
        RealtimeTaskRoute route, RealtimeSessionInfo info, TimeProvider time)
    {
        if (route.MaxSessionSeconds > 0 && time.GetUtcNow() - info.StartedAt >= TimeSpan.FromSeconds(route.MaxSessionSeconds))
        {
            return (RealtimeEndReason.MaxDuration, DurationDetail(route));
        }

        return CostLimit(route, info.Cost, info.Currency) ?? TurnLimit(route, info.Turns);
    }

    internal Task CloseIfLimitReachedAsync() => ConversationLimit(_route, _info, _time) is { } reached
        ? EndAsync(reached.Reason, reached.Detail)
        : Task.CompletedTask;

    // When the last session already used the allowance, there is no provider to connect or charge.
    internal static IRealtimeClientSession? FinishedBeforeReconnect(RealtimeTaskRoute route, RealtimeSessionInfo previous,
        RealtimeSessionOptions? options, TimeProvider time, ILogger logger)
    {
        if (ConversationLimit(route, previous, time) is not { } reached) return null;
        var info = new RealtimeSessionInfo(route.Task, previous.Model, previous.Provider, previous.ProviderModelId, previous.Currency, previous.StartedAt)
        {
            AiOperation = AiOperationScope.Current,
            EndReason = reached.Reason,
        };
        info.Continue(previous);
        LogEnded(logger, route.Task, info.Model, reached.Reason, reached.Detail, info.Cost);
        return new EndedConversation(info, options, new RealtimeSessionEndedMessage(reached.Reason, reached.Detail));
    }

    private sealed class EndedConversation(RealtimeSessionInfo info, RealtimeSessionOptions? options, RealtimeSessionEndedMessage end)
        : IRealtimeClientSession
    {
        public RealtimeSessionOptions? Options => options;

        public Task SendAsync(RealtimeClientMessage message, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(message);
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<RealtimeServerMessage> GetStreamingResponseAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.CompletedTask.ConfigureAwait(false);
            yield return end;
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
        {
            ArgumentNullException.ThrowIfNull(serviceType);
            if (serviceKey is not null) return null;
            if (serviceType == typeof(RealtimeSessionInfo)) return info;
            return serviceType.IsInstanceOfType(this) ? this : null;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public RealtimeSessionOptions? Options => _inner.Options;

    public Task SendAsync(RealtimeClientMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (Ended || _deadline.IsCancellationRequested)
        {
            // Session ended by a limit: microphone audio is not sent on (and costs nothing); the application gets the reason in the stream.
            return Task.CompletedTask;
        }

        if (message is CreateResponseRealtimeClientMessage { ToolMode: { } mode } && _inner.Options?.ToolMode is { } allowed
            && !RealtimeCatalog.Narrows(mode, allowed))
        {
            // The tool loop does not know which response a call belongs to, so the tools obey the mode of the session. The provider would
            // follow the message, and the model would be refused the very tool it was told to call.
            throw new InvalidOperationException(
                $"Ziarno: the ToolMode of the response ({RealtimeCatalog.Name(mode)}) allows calls that the ToolMode of the session ({RealtimeCatalog.Name(allowed)}) "
                + "does not. Change the mode of the session with SessionUpdateRealtimeClientMessage first.");
        }

        if (message is SessionUpdateRealtimeClientMessage update)
        {
            return UpdateAsync(update, cancellationToken);
        }

        return SendCoreAsync(message, cancellationToken);
    }

    /// <summary>
    /// Configuration change during the session: the same merge rule as when establishing it, so the voice, transcription model and limits
    /// from configuration do not disappear when the application gives only new instructions.
    /// The update gives only the changed fields: the other options from code (instructions, disabled VAD, audio format) stay as established.
    /// </summary>
    private async Task UpdateAsync(SessionUpdateRealtimeClientMessage update, CancellationToken cancellationToken)
    {
        // One change at a time: each carries everything that the earlier ones have set, also one that would be cancelled before it was sent.
        await _updating.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The identifier comes back in the error of the provider (OpenAI, Azure) and tells which change was refused.
            var id = update.MessageId is { Length: > 0 } given ? given : "ziarno_" + Guid.NewGuid().ToString("N");
            RealtimeSessionOptions merged;
            lock (_codeOptions)
            {
                var code = RealtimeCatalog.Overlay(_codeOptions[^1].Code, update.Options);
                merged = RealtimeCatalog.Merge(_route, _candidate, code);
                _codeOptions.Add((id, code));
                if (_codeOptions.Count > MaxKeptUpdates)
                {
                    _codeOptions.RemoveAt(0);
                }
            }

            try
            {
                await SendCoreAsync(
                    new SessionUpdateRealtimeClientMessage(merged) { MessageId = id, RawRepresentation = update.RawRepresentation }, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                ForgetUpdate(id);
                throw;
            }
        }
        finally
        {
            _updating.Release();
        }
    }

    /// <summary>A refused change of the settings: the next one must not carry the field that the provider did not accept, or it would be refused too.</summary>
    private void ForgetUpdate(string id)
    {
        lock (_codeOptions)
        {
            var index = _codeOptions.FindLastIndex(o => o.Update == id);
            if (index >= 0 && _codeOptions.Count > 1)
            {
                _codeOptions.RemoveAt(index);
            }
        }
    }

    /// <summary>Sends to the provider and fills the model fields in errors (sending during a conversation can fail too).</summary>
    private async Task SendCoreAsync(RealtimeClientMessage message, CancellationToken cancellationToken)
    {
        try
        {
            await _inner.SendAsync(message, cancellationToken).ConfigureAwait(false);
        }
        catch (LlmException ex)
        {
            ex.FillModel(_candidate.ModelAlias, _candidate.Provider, _candidate.ModelId);
            throw;
        }
    }

    public async IAsyncEnumerable<RealtimeServerMessage> GetStreamingResponseAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _end) is { } earlier)
        {
            await _closed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);   // the message promises a closed provider session
            yield return earlier;
            yield break;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _deadline.Token);
        var enumerator = _inner.GetStreamingResponseAsync(linked.Token).GetAsyncEnumerator(linked.Token);
        Interlocked.Increment(ref _readers);
        try
        {
            while (await ReadAsync(enumerator, cancellationToken).ConfigureAwait(false) is { } message)
            {
                if (FinishedResponse.In(message) is not null)
                {
                    continue;
                }

                if (ReferenceEquals(message, _settled))
                {
                    _settled = null;   // before the consumer gets it: the consumer may stop reading exactly here
                }

                yield return message;

                // After a limit the consumer still gets the rest of the response that was already paid for.
                if (Volatile.Read(ref _end) is not null && _settled is null)
                {
                    break;
                }
            }
        }
        finally
        {
            try
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (Volatile.Read(ref _end) is not null && ex is not OutOfMemoryException)
            {
                // The provider stream was interrupted by a limit; an error while closing it must not lose the reason the session ended.
                LogDisposeFailed(_logger, _route.Task, ex.Message);
            }
            finally
            {
                if (Interlocked.Decrement(ref _readers) == 0 && (Volatile.Read(ref _disposed) == 1 || Volatile.Read(ref _end) is not null))
                {
                    await FinishAsync().ConfigureAwait(false);
                }
            }
        }

        if (Volatile.Read(ref _end) is { } ended)
        {
            await _closed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            yield return ended;
        }
    }

    /// <summary>
    /// The next message, settled before the consumer gets it: the consumer may send in the handler or stop reading, and the session must be
    /// closed anyway when a limit was hit. Null at the end of the stream or after <see cref="DisposeAsync"/>.
    /// </summary>
    private async Task<RealtimeServerMessage?> ReadAsync(IAsyncEnumerator<RealtimeServerMessage> enumerator, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) == 1 || !await NextAsync(enumerator, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var message = enumerator.Current;
        if (message is ErrorRealtimeServerMessage { OriginatingMessageId: { } refused })
        {
            ForgetUpdate(refused);
        }

        var (reason, detail) = await AccountOnceAsync(message).ConfigureAwait(false);
        if (reason is { } why)
        {
            await EndAsync(why, detail!).ConfigureAwait(false);
        }

        // The conversation ended during the receive: a tool must not start any more, unless its response was settled before the limit.
        return Volatile.Read(ref _disposed) == 1
            || (Ended && (_settled is null || _settledLate) && message is ResponseOutputItemRealtimeServerMessage { Item: { } item } && HasCall(item))
            ? null
            : message;
    }

    /// <summary>Settles a message, or the response it announces; the end of a response that was already settled with its announcement is skipped.</summary>
    private async Task<(RealtimeEndReason?, string?)> AccountOnceAsync(RealtimeServerMessage message)
    {
        if (ReferenceEquals(message, _settled))
        {
            return (null, null);
        }

        if (FinishedResponse.In(message) is not { } finished)
        {
            return await AccountAsync(message).ConfigureAwait(false);
        }

        if (finished is ResponseCreatedRealtimeServerMessage { ResponseId: { } id } && _startedResponse is { } started && id != started)
        {
            _responseStarted = _time.GetTimestamp();   // its start is behind the announcement, in the same batch
        }

        _settled = finished;   // before the accounting: after an error there, this response is still queued and must not be charged again
        _settledLate = true;
        var end = await AccountAsync(finished).ConfigureAwait(false);
        _settledLate = Ended;   // another limit or the application may have ended the session in the meantime
        return end;
    }

    /// <summary>
    /// The end of a closed session, once: charges what the provider has sent and nobody has read any more (for example the usage of an answer
    /// interrupted halfway), and only then settles the last reservation and ends the trace. <see cref="DisposeAsync"/> does not wait for a
    /// reader, because the application may close the session from inside its loop.
    /// </summary>
    private async Task FinishAsync()
    {
        await CloseAsync().ConfigureAwait(false);
        if (Interlocked.Exchange(ref _finished, 1) == 1)
        {
            return;
        }

        IReadOnlyList<RealtimeServerMessage> unread = [];
        try
        {
            unread = UnreadMessages.TakeFrom(_inner);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogDisposeFailed(_logger, _route.Task, ex.Message);   // the session of another provider may refuse any question once it is closed
        }

        foreach (var message in unread)
        {
            try
            {
                await AccountOnceAsync(message).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogDisposeFailed(_logger, _route.Task, ex.Message);   // the other costs, the reservation and the trace still have to be finished
            }
        }

        if (_awaitingUsage && _info.EndReason == RealtimeEndReason.MaxDuration)
        {
            // The deadline cut off an active response. Missing usage does not imply a zero charge.
            try
            {
                using var operation = AiOperationScope.Restore(_info.AiOperation);
                UsageScope.MarkCostIncomplete();
                await _reporter.ReportAsync(new LlmUsageRecord
                {
                    AiOperation = _info.AiOperation,
                    Task = _route.Task,
                    Model = _candidate.ModelAlias,
                    Provider = _candidate.Provider,
                    ProviderModelId = _candidate.ModelId,
                    Operation = "realtime",
                    Streaming = true,
                    Success = false,
                    Error = LlmErrorKind.Timeout,
                    TokenSource = UsageTokenSource.Unknown,
                    Currency = _candidate.Pricing?.Currency,
                    Duration = _time.GetElapsedTime(_responseStarted),
                    Timestamp = _time.GetUtcNow(),
                }, CancellationToken.None, _payer, exactPayer: true).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogDisposeFailed(_logger, _route.Task, ex.Message);
            }
        }

        var open = Interlocked.Exchange(ref _reservation, null);
        if (open is null && _owed > 0 && _budget is not null)
        {
            try
            {
                // The response that ended the session took the last reservation, and more costs were waiting behind it.
                open = await ReserveAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogDisposeFailed(_logger, _route.Task, ex.Message);
            }
        }

        if (open is not null)
        {
            await BudgetGuard.SettleAsync(_budget!, open, _owed, _logger).ConfigureAwait(false);
        }

        if (_activity is not null)
        {
            // The trace covers this session, not the whole conversation; otherwise the sum of the traces would count the earlier part twice.
            _activity.SetTag("ziarno.cost", (double)(_info.Cost - _carried.Cost));
            _activity.SetTag("ziarno.responses", _info.Responses - _carried.Responses);
            _activity.SetTag("ziarno.turns", _info.Turns - _carried.Turns);
            _activity.RecordUsage(_info.InputTokens - _carried.Input, _info.OutputTokens - _carried.Output, _info.Model);
            if (Volatile.Read(ref _end) is { } end)
            {
                _activity.SetTag("ziarno.end_reason", end.Reason.ToString());
            }

            _activity.Dispose();
        }
    }

    private ValueTask<BudgetReservation?> ReserveAsync() => BudgetGuard.ReserveVoiceAsync(
        _budget!, _payer, requireSubject: false, "Voice session", _route.Task, _candidate, CancellationToken.None);

    /// <summary>The next provider message; false when the provider closed the stream or the time limit did.</summary>
    private async Task<bool> NextAsync(IAsyncEnumerator<RealtimeServerMessage> enumerator, CancellationToken cancellationToken)
    {
        try
        {
            if (await enumerator.MoveNextAsync().ConfigureAwait(false))
            {
                return true;
            }
        }
        catch (Exception ex) when (_deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested
            && ex is OperationCanceledException or ObjectDisposedException or System.Net.WebSockets.WebSocketException or LlmException)
        {
            // Cancelling the receive aborts the WebSocket connection: this is our time limit, not a provider failure.
        }
        catch (LlmException ex)
        {
            ex.FillModel(_candidate.ModelAlias, _candidate.Provider, _candidate.ModelId);   // error during the conversation
            throw;
        }

        if (_deadline.IsCancellationRequested)
        {
            await EndOnDeadlineAsync().ConfigureAwait(false);
        }

        return false;
    }

    private Task EndOnDeadlineAsync() => EndAsync(RealtimeEndReason.MaxDuration, DurationDetail(_route));

    private static string DurationDetail(RealtimeTaskRoute route) => ZiarnoTexts.Polish
        ? $"Sesja trwała {route.MaxSessionSeconds} s — limit czasu zadania „{route.Task}”."
        : $"The session lasted {route.MaxSessionSeconds} s — the time limit of task '{route.Task}'.";

    /// <summary>
    /// Ends the session on a Ziarno limit, once: nothing more is sent, the reason is recorded and the provider connection is closed, so the
    /// response in progress adds no more tokens. The open reservation stays for <see cref="FinishAsync"/> or the accounting in progress.
    /// </summary>
    private async Task EndAsync(RealtimeEndReason reason, string detail)
    {
        var message = new RealtimeSessionEndedMessage(reason, detail)
        {
            Budget = reason == RealtimeEndReason.BudgetExceeded ? _budgetExceeded : null,
        };
        if (Volatile.Read(ref _disposed) == 1)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _end, message, null) is null)
        {
            _info.EndReason = reason;
            LogEnded(_logger, _route.Task, _candidate.ModelAlias, reason, detail, _info.Cost);
        }

        await CloseAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Closes the provider session once and waits until it has closed, whoever started it: a limit, the application or both at the same time. The
    /// provider's own second call may return at once, and closing also hangs up a browser call.
    /// </summary>
    private async Task CloseAsync()
    {
        if (Interlocked.Exchange(ref _closing, 1) == 1)
        {
            await _closed.Task.ConfigureAwait(false);
            return;
        }

        try
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogDisposeFailed(_logger, _route.Task, ex.Message);
        }
        finally
        {
            _closed.TrySetResult();
        }
    }

    /// <summary>Cost of a response or transcription: usage record, session total, budget; returns the end reason when a limit was hit.</summary>
    private async Task<(RealtimeEndReason?, string?)> AccountAsync(RealtimeServerMessage message)
    {
        if (message.Type == RealtimeServerMessageType.ResponseCreated)
        {
            _responseStarted = _time.GetTimestamp();
            _startedResponse = (message as ResponseCreatedRealtimeServerMessage)?.ResponseId;
            _awaitingUsage = _settled is not ResponseCreatedRealtimeServerMessage paid || paid.ResponseId != _startedResponse;
            return (null, null);
        }

        if (message.Type == ZiarnoRealtimeMessageTypes.SessionResumed)
        {
            // A new provider connection in the same session: the time and cost limits keep counting from the start of the session.
            _info.AddResumption();
            _activity?.SetTag("ziarno.resumptions", _info.Resumptions);
            return (null, null);
        }

        // A conversation turn = a model response. A response with a tool call (also with a spoken "let me check") is a step of the same turn,
        // which ends with the response that uses the result, also when the call did not run. A failed response (status failed — provider error)
        // does not consume the limit.
        if (message is ResponseCreatedRealtimeServerMessage result && result.Type == RealtimeServerMessageType.ResponseDone)
        {
            _awaitingUsage = _awaitingUsage && result.Usage is null && result.Status != "failed" && _deadline.IsCancellationRequested;
        }

        var turnEnded = message is ResponseCreatedRealtimeServerMessage finished
            && message.Type == RealtimeServerMessageType.ResponseDone
            && finished.Status != "failed"
            && !HasToolCalls(finished);
        UsageDetails? usage;
        string operation;
        string alias;
        string? modelId;
        ModelPricing? pricing;
        switch (message)
        {
            case ResponseCreatedRealtimeServerMessage { Usage: { } used } response when message.Type == RealtimeServerMessageType.ResponseDone:
                usage = used;
                operation = "realtime";
                alias = _candidate.ModelAlias;
                modelId = _candidate.ModelId;
                pricing = _candidate.Pricing;
                break;
            case InputAudioTranscriptionRealtimeServerMessage { Usage: { } used } when message.Type == RealtimeServerMessageType.InputAudioTranscriptionCompleted:
                usage = used;
                operation = "realtime-transcription";
                alias = _candidate.TranscriptionAlias ?? _candidate.ModelAlias;
                modelId = _candidate.TranscriptionModelId;
                pricing = _candidate.TranscriptionPricing;
                break;
            default:
                return turnEnded ? CountTurn() : (null, null);
        }

        var cost = pricing?.Calculate(usage);
        var audioDurationMs = usage.AdditionalCounts?.TryGetValue(ZiarnoKeys.AudioDurationMs, out var audioMs) == true ? audioMs : 0;
        var hasTokens = (usage.InputTokenCount ?? 0) > 0 || (usage.OutputTokenCount ?? 0) > 0
            || (usage.InputAudioTokenCount ?? 0) > 0 || (usage.OutputAudioTokenCount ?? 0) > 0;
        var tokenSource = hasTokens
            ? UsageTokenSource.Provider
            : audioDurationMs > 0 && pricing?.AudioInputPerMinute is not null
                ? UsageTokenSource.UnitBilled
                : UsageTokenSource.Unknown;
        var record = new LlmUsageRecord
        {
            AiOperation = _info.AiOperation,
            Task = _route.Task,
            Model = alias,
            Provider = _candidate.Provider,
            ProviderModelId = modelId,
            Operation = operation,
            Streaming = true,
            InputTokens = usage.InputTokenCount ?? 0,
            CachedInputTokens = usage.CachedInputTokenCount ?? 0,
            OutputTokens = usage.OutputTokenCount ?? 0,
            ReasoningTokens = usage.ReasoningTokenCount ?? 0,
            InputAudioTokens = usage.InputAudioTokenCount ?? 0,
            OutputAudioTokens = usage.OutputAudioTokenCount ?? 0,
            AudioDurationMs = audioDurationMs,
            TokenSource = tokenSource,
            Cost = cost,
            Currency = pricing?.Currency,
            Duration = operation == "realtime" ? _time.GetElapsedTime(_responseStarted) : TimeSpan.Zero,
            Timestamp = _time.GetUtcNow(),
        };
        if (message is ResponseCreatedRealtimeServerMessage done)
        {
            done.AdditionalProperties ??= [];
            done.AdditionalProperties[ZiarnoKeys.Model] = alias;
            done.AdditionalProperties[ZiarnoKeys.Provider] = _candidate.Provider;
            if (cost is not null)
            {
                done.AdditionalProperties[ZiarnoKeys.Cost] = cost.Value;
                done.AdditionalProperties[ZiarnoKeys.Currency] = pricing!.Currency;
            }
        }

        var total = _info.Add(cost ?? 0, operation == "realtime", record.InputTokens, record.OutputTokens, record.Currency);
        var end = turnEnded ? CountTurn() : (null, null);   // a response ending the conversation on cost still counts as a turn
        if (CostLimit(_route, total, _info.Currency) is { } expensive)
        {
            end = expensive;
        }

        BudgetReservation? open = null;
        if (Ended)
        {
            _owed += cost ?? 0;
        }
        else if ((open = Interlocked.Exchange(ref _reservation, null)) is not null)
        {
            await BudgetGuard.SettleAsync(_budget!, open, cost ?? 0, _logger).ConfigureAwait(false);
        }

        // The record is reported without a cancellation token: the response is already paid for, even when the application is just ending the conversation.
        using (AiOperationScope.Restore(_info.AiOperation))
        {
            await _reporter.ReportAsync(record, CancellationToken.None, _payer, exactPayer: true).ConfigureAwait(false);
        }

        // The next reservation is only for a session that goes on (not after a limit, and not after the application has closed it).
        if (open is not null && end.Item1 is null && !Ended)
        {
            try
            {
                Interlocked.Exchange(ref _reservation, await ReserveAsync().ConfigureAwait(false));
            }
            catch (LlmException ex) when (ex.Kind is LlmErrorKind.BudgetExceeded or LlmErrorKind.InvalidRequest)   // also a counter taken by another currency
            {
                _budgetExceeded = ex.Budget;
                return (RealtimeEndReason.BudgetExceeded, (ZiarnoTexts.Polish
                    ? $"Budżet nie pozwala na dalszą rozmowę: {ex.Message}"
                    : $"The budget does not allow the conversation to continue: {ex.Message}"));
            }
            catch (Exception ex) when (Ended && ex is not OutOfMemoryException)
            {
                LogDisposeFailed(_logger, _route.Task, ex.Message);   // closed in the meantime, so the session does not need the next reservation
            }
        }

        return end;
    }

    /// <summary>Count the response before checking <see cref="RealtimeTaskRoute.MaxTurns"/>.</summary>
    private (RealtimeEndReason?, string?) CountTurn() => TurnLimit(_route, _info.AddTurn()) is { } reached ? reached : (null, null);

    private static (RealtimeEndReason Reason, string Detail)? TurnLimit(RealtimeTaskRoute route, int turns) => route.MaxTurns is { } max && turns >= max
        ? (RealtimeEndReason.MaxTurns,
            ZiarnoTexts.Polish
                ? $"Rozmowa miała {Polish.PolishPlural.Format(turns, "odpowiedź", "odpowiedzi", "odpowiedzi")} modelu — limit tur zadania „{route.Task}” to {max}."
                : $"The conversation reached {turns} model responses — the turn limit of task '{route.Task}' is {max}.")
        : null;

    private static (RealtimeEndReason Reason, string Detail)? CostLimit(RealtimeTaskRoute route, decimal total, string? currency) => route.MaxSessionCost is { } max && total >= max
        ? (RealtimeEndReason.MaxCost,
            ZiarnoTexts.Polish
                ? $"Koszt sesji {total:0.######} {currency ?? "USD"} osiągnął limit {max:0.######} zadania „{route.Task}”."
                : $"The session cost {total:0.######} {currency ?? "USD"} reached the limit {max:0.######} of task '{route.Task}'.")
        : null;

    /// <summary>
    /// A response with a tool call: the tool loop is about to send the result and request a response. Counting it as a turn when it is the
    /// last allowed one would end the conversation before the user hears the result.
    /// </summary>
    private static bool HasToolCalls(ResponseCreatedRealtimeServerMessage response) =>
        response.Items?.Any(HasCall) == true;

    private static bool HasCall(RealtimeConversationItem item) => item.Contents.Any(content => content is FunctionCallContent);

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceKey is null)
        {
            if (serviceType == typeof(RealtimeSessionInfo))
            {
                return _info;
            }

            if (serviceType == typeof(ActivitySource) && _telemetry)
            {
                // The MEAI tool loop takes the activity source from here, so tool calls in voice go to Ziarno's source.
                return ZiarnoTelemetry.Source;
            }

            if (serviceType.IsInstanceOfType(this))
            {
                return this;
            }
        }

        return _inner.GetService(serviceType, serviceKey);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        await _deadlineRegistration.DisposeAsync().ConfigureAwait(false);

        // A reader may hold a paid response that is not settled yet. It then settles the rest itself: closing the provider session ends its read.
        await CloseAsync().ConfigureAwait(false);
        if (Interlocked.CompareExchange(ref _readers, 0, 0) == 0)
        {
            await FinishAsync().ConfigureAwait(false);
        }

        _deadline.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Realtime {Task}: error while ending the session: {Error}")]
    private static partial void LogDisposeFailed(ILogger logger, string task, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Realtime {Task} → {Model}: session ended by Ziarno ({Reason}): {Detail} Session cost {Cost}.")]
    private static partial void LogEnded(ILogger logger, string task, string model, RealtimeEndReason reason, string detail, decimal cost);
}
