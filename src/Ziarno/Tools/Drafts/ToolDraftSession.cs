using System.Collections.ObjectModel;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Ziarno.Tools.Execution;

namespace Ziarno.Tools;

/// <summary>A write executed automatically within a <see cref="ToolDraftSession"/> (in <see cref="ToolWriteMode.AutoExecute"/> mode), with its draft for a possible undo (<see cref="Toolbox.UndoDraftAsync"/>).</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolDrafts)]
public sealed record ToolDraftExecuted(ToolDraft Draft, object? Result)
{
    /// <summary>
    /// The execution may have taken effect, but its result is unknown (cancellation or an error after the step was claimed in the journal).
    /// Such a write also goes to the UI: the journal decides its state, and undo is available when the journal allows it.
    /// </summary>
    public bool Uncertain { get; init; }
}

/// <summary>
/// A single turn of preparing drafts. Only a complete finish of the Ziarno loop call allows Seal.
/// The application saves the returned drafts in its own store; it does not save temporary tool results as finished drafts.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolDrafts)]
public sealed class ToolDraftSession
{
    // Both variants are parsed back by ToolDraft.TryParseCapturedId, whatever the current language is.
    internal static readonly (string Prefix, string Suffix) EnglishCapture =
        ("Write draft prepared: ", ". It will be available in the application after this turn completes successfully; nothing has been executed yet.");

    internal static readonly (string Prefix, string Suffix) PolishCapture =
        ("Przygotowano szkic zapisu ", ". Będzie dostępny w aplikacji po poprawnym zakończeniu tej tury; nic nie zostało jeszcze wykonane.");

    private readonly ToolContext _caller;
    private readonly ToolDraftOptions _options;
    private readonly string _policyHash;
    private readonly Toolbox _owner;
    private readonly string? _pinnedPolicyVersion;
    private readonly HashSet<string>? _untrustedInputExemptTools;
    private readonly ILogger _logger;
    private readonly Dictionary<string, ToolDraft> _pending = new(StringComparer.Ordinal);
    // All writes executed in this turn, in execution order and without a limit: each one must get a card with the undo action.
    private readonly List<ToolDraftExecuted> _autoExecuted = [];
    private readonly object _lifecycle = new();
    private IList<AITool> _tools = Array.Empty<AITool>();
    private IReadOnlyList<ToolDraftExecuted> _sealedAutoExecuted = [];
    private int _state; // 0 new, 1 call in progress, 2 completed, 3 interrupted, 4 sealed
    private int _active;

    internal ToolDraftSession(
        Toolbox owner,
        ToolContext caller,
        ToolDraftOptions options,
        string? pinnedPolicyVersion = null,
        HashSet<string>? untrustedInputExemptTools = null,
        ILogger? logger = null)
    {
        _owner = owner;
        _caller = caller;
        _options = options;
        _pinnedPolicyVersion = pinnedPolicyVersion;
        _untrustedInputExemptTools = untrustedInputExemptTools;
        _logger = logger ?? NullLogger.Instance;
        ToolDraftValues.Caller(caller);
        ToolDraftValues.Resource(options.Resource);
        if (!Enum.IsDefined(owner.OnInjection) || !Enum.IsDefined(owner.GuardFailure) || !Enum.IsDefined(owner.UntrustedWritePolicy))
            throw new ToolDraftException(ToolDraftFailure.Unsupported);
        ArgumentNullException.ThrowIfNull(options.TimeProvider);
        ArgumentNullException.ThrowIfNull(options.AuthorizeAsync);
        ToolDraftValues.Lifetime(options.TimeProvider.GetUtcNow(), options.ExpiresAt);
        _policyHash = ToolDraftValues.PolicyHash(owner, caller);
        Observer = new DraftTurnObserver(this);
    }

    /// <summary>The whole catalog of this session, for ChatOptions.Tools; do not combine it with tools from outside the session.</summary>
    public IList<AITool> Tools => _tools;
    internal InjectionState Injection { get; } = new(perTurn: false);
    internal DraftTurnObserver Observer { get; }
    internal void SetTools(List<AITool> tools) => _tools = new DraftToolList(tools, Observer);

    /// <summary>
    /// Seals after a successful response or a fully read stream. A late detection also holds an earlier draft.
    /// Held is a permanent refusal of execution, even when a later context has Mode.AutoExecute.
    /// </summary>
    public IReadOnlyList<ToolDraft> Seal()
    {
        ToolDraft[] sealedPending;
        lock (_lifecycle)
        {
            if (_state != 2) throw new ToolDraftException(ToolDraftFailure.NotComplete);
            var detected = Injection.IsDetected(null);
            var failed = Injection.IsGuardFailed(null);
            lock (_pending)
            {
                // Executed writes before the expiry check: expired drafts must not hide writes that have already been executed.
                _sealedAutoExecuted = _autoExecuted
                    .Select(entry => entry with { Draft = entry.Draft with { Guard = new ToolDraftGuard(detected, failed, IsWritesHeldForTool(entry.Draft.Tool), _policyHash) } })
                    .ToArray();
                sealedPending = _pending.Values
                    .Select(draft => draft with { Guard = new ToolDraftGuard(detected, failed, IsWritesHeldForTool(draft.Tool), _policyHash) })
                    .ToArray();
            }

            _state = 4;
        }

        if (_options.TimeProvider.GetUtcNow() >= _options.ExpiresAt) throw new ToolDraftException(ToolDraftFailure.Expired);
        return sealedPending;
    }

    /// <summary>
    /// Returns writes executed immediately in <see cref="ToolWriteMode.AutoExecute"/> mode (to register in the UI and undo with
    /// <see cref="Toolbox.UndoDraftAsync"/>). Works after any end of the turn, also one interrupted by an exception, a cancellation
    /// or a broken stream: a write that was executed must be undoable regardless of what happens to the rest of the turn. After
    /// <see cref="Seal"/> the drafts carry the final guard verdict; without sealing, the verdict from the moment of execution. A write still
    /// running when the turn was interrupted is listed as <see cref="ToolDraftExecuted.Uncertain"/>, and
    /// <see cref="Toolbox.GetDraftExecutionStateAsync"/> tells later how it ended.
    /// </summary>
    public IReadOnlyList<ToolDraftExecuted> GetAutoExecuted()
    {
        lock (_lifecycle)
        {
            if (_state is 0 or 1)
            {
                throw new ToolDraftException(ToolDraftFailure.NotComplete);
            }

            if (_state == 4)
            {
                return _sealedAutoExecuted;
            }

            lock (_pending)
            {
                return _autoExecuted.ToArray();
            }
        }
    }

    /// <summary>
    /// Covers an external <see cref="IChatClient"/> loop (e.g. a raw <see cref="FunctionInvokingChatClient"/> outside <c>IZiarno.Chat</c>)
    /// with the same turn observer as <c>CallCostChatClient</c>, without exposing manual control of completion to application code.
    /// </summary>
    public static IChatClient ObserveTurns(IChatClient innerClient)
    {
        ArgumentNullException.ThrowIfNull(innerClient);
        return innerClient.GetService<ObservedDraftTurnChatClient>() is not null
            || innerClient.GetService<Ziarno.Pipeline.CallCostChatClient>() is not null
            ? innerClient
            : new ObservedDraftTurnChatClient(innerClient);
    }

    internal void Begin()
    {
        lock (_lifecycle)
        {
            if (_state != 0)
            {
                throw new ToolDraftException(ToolDraftFailure.AlreadyUsed);
            }

            _state = 1;
        }
    }

    internal void End(bool completed)
    {
        lock (_lifecycle)
        {
            if (_state == 1)
            {
                _state = completed && _active == 0 ? 2 : 3;
            }
        }
    }

    private bool IsWritesHeldForTool(string? toolName)
    {
        // The UntrustedInputExemptTools exception applies only to AutoExecute mode (consistent with ContextualFunction and ToolWritePolicy).
        var untrustedInputBlocked = _caller.UntrustedInput
            && (_caller.Mode != ToolWriteMode.AutoExecute
                || toolName is null
                || _untrustedInputExemptTools is null
                || !_untrustedInputExemptTools.Contains(toolName));

        return (_owner.OnInjection == InjectionResponse.WarnAndHoldWrites && Injection.IsDetected(null))
            || (_owner.GuardFailure == GuardFailureMode.Suspicious && Injection.IsGuardFailed(null))
            || Injection.IsPolicyChanged(null)
            || (_owner.UntrustedWritePolicy == UntrustedDataWritePolicy.HoldWrites && (untrustedInputBlocked || Injection.HasUntrustedData(null)));
    }

    internal IDisposable EnterInvocation()
    {
        lock (_lifecycle)
        {
            CheckRunning();
            _active++;
            return new Invocation(this);
        }
    }

    private sealed class Invocation(ToolDraftSession session) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                lock (session._lifecycle) session._active--;
            }
        }
    }

    internal void CheckRunning()
    {
        if (Volatile.Read(ref _state) != 1) throw new ToolDraftException(ToolDraftFailure.NotComplete);
    }

    private async ValueTask<(ToolDraft Draft, AIFunctionArguments Arguments)> PrepareAsync(
        JournaledAIFunction journal, AIFunctionArguments arguments, bool capture, CancellationToken ct)
    {
        CheckRunning();
        var now = _options.TimeProvider.GetUtcNow();
        ToolDraftValues.Lifetime(now, _options.ExpiresAt);
        var snapshot = ToolArgumentsSnapshot.Create(arguments);
        var frozen = snapshot.Copy(arguments);
        var call = new FunctionCallContent("draft", journal.Name, frozen);
        if (!(capture ? ToolArguments.IsValidForCapture(journal, call) : ToolArguments.IsValid(journal, call)))
            throw new ToolDraftException(ToolDraftFailure.Invalid);
        var request = journal.PrepareDraft(_caller, frozen); // Without Claim and without entering the callback.
        var id = ToolDraftValues.ExecutionId(_caller.Tenant, _options.Resource, request.ExecutionId);
        var draft = new ToolDraft(id, request.ExecutionId, _caller.Tenant, _caller.User!, _options.Resource, journal.Name,
            request.Version, ToolDraftValues.SchemaHash(journal), snapshot.Json, snapshot.Hash, request.ResultRetention,
            now, _options.ExpiresAt, new(false, false, false, _policyHash))
        {
            ProposalId = ToolDraftValues.NewProposalId(),
        };
        var operation = capture ? ToolDraftOperation.Prepare : ToolDraftOperation.Execute;
        await _options.AuthorizeAsync(new(_caller, _options.Resource, id, journal.Name, request.Version) { Operation = operation }, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (_options.TimeProvider.GetUtcNow() >= draft.ExpiresAt) throw new ToolDraftException(ToolDraftFailure.Expired);
        return (draft, frozen);
    }

    internal async ValueTask<object?> ExecuteAutoAsync(JournaledAIFunction journal, AIFunctionArguments arguments, CancellationToken ct)
    {
        var (draft, frozen) = await PrepareAsync(journal, arguments, capture: false, ct).ConfigureAwait(false);
        CheckRunning();
        // Authorization may have waited for the database while another read detected a prompt injection or the write policy changed.
        if (IsWritesHeldForTool(journal.Name)) throw new ToolDraftException(ToolDraftFailure.Held);
        if (_caller.Mode == ToolWriteMode.AutoExecute && _caller.WritePolicyVerifierAsync is { } verifyPolicy)
        {
            var policyStillValid = await Toolbox.VerifyAutoExecutePolicyAsync(
                verifyPolicy, _caller, _pinnedPolicyVersion, Injection, turn: null, _logger, journal.Name, ct).ConfigureAwait(false);
            if (!policyStillValid)
            {
                Injection.MarkPolicyChanged(null);
                throw new ToolDraftException(ToolDraftFailure.Held);
            }

            CheckRunning();
            if (IsWritesHeldForTool(journal.Name)) throw new ToolDraftException(ToolDraftFailure.Held);
        }
        object? result;
        ToolDraftExecuted? claimed = null;
        var held = false;
        try
        {
            // From the claim on, the effect may have occurred, also when the turn ends before the tool: show a card with an uncertain state that
            // the journal resolves, never silently omit the card. The lock of End: a new write starts either with a card in the turn, or not at all.
            result = await journal.InvokeDraftAsync(_caller, draft, frozen, _options.TimeProvider, ct, fresh =>
            {
                lock (_lifecycle)
                {
                    // Another tool of the round may have brought in untrusted data while the journal answered.
                    if (fresh && (_state != 1 || (held = IsWritesHeldForTool(journal.Name)))) return false;
                    Record(claimed = new ToolDraftExecuted(draft, null) { Uncertain = true });
                    return true;
                }
            }).ConfigureAwait(false);
        }
        catch (ToolDraftException ex) when (held && ex.Reason == ToolDraftFailure.NotComplete)
        {
            throw new ToolDraftException(ToolDraftFailure.Held);
        }
        catch (ToolExecutionException ex) when (ex.Kind is ToolExecutionErrorKind.Conflict or ToolExecutionErrorKind.Undone or ToolExecutionErrorKind.ResultUnavailable)
        {
            // The journal refused: this call wrote nothing.
            lock (_pending) _autoExecuted.RemoveAll(e => ReferenceEquals(e, claimed));
            throw;
        }

        Record(new ToolDraftExecuted(draft, result));
        return result;
    }

    /// <summary>One card for one step. A retry brings the last known result, but its own interruption does not take a known one away.</summary>
    private void Record(ToolDraftExecuted executed)
    {
        lock (_pending)
        {
            var index = _autoExecuted.FindIndex(e => e.Draft.Id == executed.Draft.Id);
            if (index < 0)
            {
                _autoExecuted.Add(executed);
            }
            else if (!executed.Uncertain)
            {
                _autoExecuted[index] = executed;
            }
        }
    }

    internal async ValueTask<object?> CaptureAsync(JournaledAIFunction journal, AIFunctionArguments arguments, CancellationToken ct)
    {
        var (draft, _) = await PrepareAsync(journal, arguments, capture: true, ct).ConfigureAwait(false);
        CheckRunning();
        if (IsWritesHeldForTool(journal.Name)) throw new ToolDraftException(ToolDraftFailure.Held);
        lock (_pending)
        {
            if (_pending.TryGetValue(draft.Id, out var previous))
            {
                if (previous.Tool != draft.Tool || previous.Version != draft.Version || previous.ArgumentsHash != draft.ArgumentsHash
                    || previous.SchemaHash != draft.SchemaHash || previous.ResultRetention != draft.ResultRetention)
                    throw new ToolDraftException(ToolDraftFailure.Invalid);
            }
            else
            {
                if (_pending.Count >= 128) throw new ToolDraftException(ToolDraftFailure.Invalid);
                _pending.Add(draft.Id, draft);
            }
        }
        var (prefix, suffix) = ZiarnoTexts.Polish ? PolishCapture : EnglishCapture;
        return prefix + draft.Id + suffix;
    }
}

// A marker detected by the loop, not a bool passed by the application. No new chat interface.
internal interface IToolDraftObserver
{
    void Begin();
    void End(bool completed);
}

internal sealed class DraftTurnObserver(ToolDraftSession session) : IToolDraftObserver
{
    public void Begin() => session.Begin();
    public void End(bool completed) => session.End(completed);

    internal static IToolDraftObserver? Find(IList<AITool>? tools)
    {
        IToolDraftObserver? observer = (tools as DraftToolList)?.Observer;
        if (tools is null) return null;
        foreach (var tool in tools)
        {
            if (tool.GetService(typeof(IToolDraftObserver)) is not IToolDraftObserver found)
            {
                if (observer is not null) throw new ToolDraftException(ToolDraftFailure.Unsupported);
                continue;
            }
            if (observer is not null && !ReferenceEquals(observer, found)) throw new ToolDraftException(ToolDraftFailure.Unsupported);
            observer = found;
        }
        if (observer is not null && tools.Any(tool => !ReferenceEquals(tool.GetService(typeof(IToolDraftObserver)), observer)))
            throw new ToolDraftException(ToolDraftFailure.Unsupported);
        return observer;
    }
}

internal sealed class DraftToolList(IList<AITool> tools, IToolDraftObserver observer) : ReadOnlyCollection<AITool>(tools)
{
    internal IToolDraftObserver Observer { get; } = observer;
}

internal sealed class ObservedDraftTurnChatClient(IChatClient innerClient) : DelegatingChatClient(innerClient)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var observer = DraftTurnObserver.Find(options?.Tools);
        observer?.Begin();
        var completed = false;
        try
        {
            var response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            if (observer is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            completed = true;
            return response;
        }
        finally
        {
            observer?.End(completed);
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var observer = DraftTurnObserver.Find(options?.Tools);
        observer?.Begin();
        var completed = false;
        try
        {
            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
            {
                yield return update;
            }

            if (observer is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            completed = true;
        }
        finally
        {
            observer?.End(completed);
        }
    }
}

internal static class ToolDraftValues
{
    private static long _proposalSequence;

    // The counter orders simultaneous proposals in this process. A GUID distinguishes processes and restarts.
    internal static string NewProposalId() =>
        string.Create(CultureInfo.InvariantCulture, $"{Interlocked.Increment(ref _proposalSequence):D19}-{Guid.NewGuid():N}");

    internal static bool MoreRecent(ToolDraft draft, ToolDraft stored)
    {
        if (draft.CreatedAt != stored.CreatedAt) return draft.CreatedAt > stored.CreatedAt;
        var order = string.CompareOrdinal(draft.ProposalId, stored.ProposalId);
        return order > 0 || (order == 0 && draft.ExpiresAt > stored.ExpiresAt);
    }

    internal static void Caller(ToolContext caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ExecutionValues.Metadata(caller.Tenant, nameof(caller.Tenant), 200);
        ExecutionValues.Metadata(caller.User!, nameof(caller.User), 200);
        if (!Enum.IsDefined(caller.Mode)) throw new ToolDraftException(ToolDraftFailure.Invalid);
    }

    internal static void Resource(ToolDraftResource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ExecutionValues.Metadata(resource.Kind, nameof(resource.Kind), 64);
        ExecutionValues.Metadata(resource.Id, nameof(resource.Id), 200);
    }

    internal static void Lifetime(DateTimeOffset created, DateTimeOffset expires)
    {
        if (expires <= created || expires - created > TimeSpan.FromDays(365)) throw new ToolDraftException(ToolDraftFailure.Expired);
    }

    internal static string SchemaHash(AIFunction function) =>
        Digest("ziarno-tool-draft-schema:1\0" + function.JsonSchema.GetRawText());

    internal static string PolicyHash(Toolbox owner, ToolContext caller)
    {
        var text = new StringBuilder("ziarno-tool-draft-policy:1\0")
            .Append((int)owner.OnInjection).Append('\0').Append((int)owner.GuardFailure).Append('\0')
            .Append(owner.Guard is not null ? '1' : '0').Append('\0')
            .Append(owner.GuardThreshold?.ToString("R", CultureInfo.InvariantCulture) ?? "default").Append('\0');
        var criteria = caller.GuardCriteria ?? InjectionGuardCriteria.Current;
        foreach (var group in new[] { criteria?.AssistantNames, criteria?.Examples })
        {
            var values = InjectionGuardCriteria.Clean(group);
            text.Append(values.Count).Append(':');
            foreach (var value in values) text.Append(value.Length).Append(':').Append(value);
            text.Append('\0');
        }
        if (owner.UntrustedWritePolicy != UntrustedDataWritePolicy.Allow)
        {
            text.Append("ut:").Append((int)owner.UntrustedWritePolicy).Append('\0');
        }
        return Digest(text.ToString());
    }

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(ExecutionValues.Utf8.GetBytes(value))).ToLowerInvariant();

    internal static string ApprovalHash(ToolDraft draft)
    {
        // Milliseconds survive a round trip through every database.
        var created = draft.CreatedAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var text = new StringBuilder(draft.ProposalId is null ? "ziarno-tool-draft-approval:2\0" : "ziarno-tool-draft-approval:3\0");
        if (draft.ProposalId is { } proposal) text.Append(proposal.Length).Append(':').Append(proposal);
        foreach (var value in new[] { draft.Tool, draft.Version, draft.SchemaHash, draft.ArgumentsHash, created })
            text.Append(value.Length).Append(':').Append(value);
        return Digest(text.ToString());
    }

    /// <summary>Both drafts write the same thing; they may still be separate proposals.</summary>
    internal static bool SameWrite(ToolDraft a, ToolDraft b) =>
        a.Tool == b.Tool && a.Version == b.Version && a.SchemaHash == b.SchemaHash && a.ArgumentsHash == b.ArgumentsHash && a.ResultRetention == b.ResultRetention;

    internal static string RequestVersion(string version, string schemaHash) =>
        "draft-v1:" + Digest("ziarno-tool-draft-version:1\0" + version.Length.ToString(CultureInfo.InvariantCulture) + ":" + version + schemaHash);

    // The resource is a hard part of the journal key namespace. Version and arguments remain a Conflict condition, not a new ID.
    internal static string ExecutionId(string tenant, ToolDraftResource resource, string baseId)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("ziarno-tool-draft-key:1\0"u8);
        Span<byte> length = stackalloc byte[4];
        foreach (var value in new[] { tenant, resource.Kind, resource.Id, baseId })
        {
            var bytes = ExecutionValues.Utf8.GetBytes(value);
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    internal static AIFunctionArguments Arguments(ToolDraft draft)
    {
        try
        {
            if (draft is null || draft.Resource is null || draft.Guard is null) throw new ToolDraftException(ToolDraftFailure.Invalid);
            ExecutionValues.Metadata(draft.Id, nameof(draft.Id), 128);
            if (draft.ProposalId is { } proposal) ExecutionValues.Metadata(proposal, nameof(draft.ProposalId), 64);
            ExecutionValues.Metadata(draft.BaseExecutionId, nameof(draft.BaseExecutionId), 128);
            ExecutionValues.Metadata(draft.Tenant, nameof(draft.Tenant), 200);
            ExecutionValues.Metadata(draft.Actor, nameof(draft.Actor), 200);
            Resource(draft.Resource);
            if (draft.Id != ExecutionId(draft.Tenant, draft.Resource, draft.BaseExecutionId)) throw new ToolDraftException(ToolDraftFailure.Invalid);
            ExecutionValues.Metadata(draft.Tool, nameof(draft.Tool), 64);
            ExecutionValues.Metadata(draft.Version, nameof(draft.Version), 100);
            ExecutionValues.Retention(draft.ResultRetention);
            Lifetime(draft.CreatedAt, draft.ExpiresAt);
            foreach (var hash in new[] { draft.SchemaHash, draft.ArgumentsHash, draft.Guard.PolicyHash })
                if (hash is null || hash.Length != 64 || hash.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
                    throw new ToolDraftException(ToolDraftFailure.Invalid);
            if (draft.ArgumentsJson is null || ExecutionValues.Utf8.GetByteCount(draft.ArgumentsJson) > ToolArgumentsSnapshot.MaxBytes)
                throw new ToolDraftException(ToolDraftFailure.Invalid);
            using var document = JsonDocument.Parse(draft.ArgumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new ToolDraftException(ToolDraftFailure.Invalid);
            ToolArgumentsSnapshot.ValidateJson(document.RootElement, depth: -1);   // ToolArgumentsSnapshot counts from each argument
            var arguments = new AIFunctionArguments(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject()) arguments.Add(property.Name, property.Value.Clone());
            if (ToolArgumentsSnapshot.Create(arguments).Hash != draft.ArgumentsHash) throw new ToolDraftException(ToolDraftFailure.Invalid);
            return arguments;
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException)
        {
            throw new ToolDraftException(ToolDraftFailure.Invalid);
        }
    }
}
