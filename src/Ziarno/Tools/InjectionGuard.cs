using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Ziarno.Tools;

/// <summary>
/// Guard for untrusted data: before a tool result (an email, a business partner's name, a transfer title, a web page) reaches the model,
/// it checks whether the content tries to steer the assistant. An implementation can use a decision model or an LLM.
/// Connect it through <see cref="Toolbox.Guard"/>.
/// </summary>
public interface IInjectionGuard
{
    /// <summary>Probability that the content contains instructions for the assistant or the model (0–1).</summary>
    Task<double> CheckAsync(string content, CancellationToken cancellationToken = default);

    /// <summary>
    /// Probability and the guard threshold for the model that assessed the content. Decision models are calibrated differently: some
    /// separate prompt injections at 0.5, others at about 0.15–0.2. <see cref="Toolbox"/> calls this method;
    /// by default it is <see cref="CheckAsync"/> without its own threshold (Toolbox uses <see cref="Toolbox.GuardThreshold"/> or 0.5). A guard
    /// wrapped by the application (e.g. one that counts cost) must forward this method so that the model threshold is not lost.
    /// </summary>
    async Task<InjectionCheck> InspectAsync(string content, CancellationToken cancellationToken = default) =>
        new(await CheckAsync(content, cancellationToken).ConfigureAwait(false), null);
}

/// <summary>Guard result: the probability of a steering attempt and the threshold of the model that assessed it (null when it has no threshold of its own).</summary>
/// <param name="Probability">Probability (0–1) that the content contains instructions for the assistant.</param>
/// <param name="Threshold">Threshold that suits the guard's model, or null.</param>
public readonly record struct InjectionCheck(double Probability, double? Threshold)
{
    /// <summary>
    /// Whether an LLM checked the content (the guard's cascade or LLM mode). An LLM answers yes/no, so then
    /// <see cref="Probability"/> is 1 (detection) or the decision model's result below the threshold that the LLM confirmed as clean.
    /// </summary>
    public bool Reviewed { get; init; }
}

/// <summary>
/// Guard criteria from the application, e.g. per institution: the assistant's names and the forms used to address it
/// (a given name, a colloquial "hey bot"), and examples of requests in the language of the domain ("a grade to a teacher or a parent").
/// They come from the server (tenant settings), never from the model, and go only into the guard's question, not into the chat instructions.
/// Without criteria the guard asks its standard question. Pass them through <see cref="ToolContext.GuardCriteria"/> (per call of
/// <see cref="Toolbox.For"/>; more reliable, because it travels with the tenant) or the flow scope <see cref="Use"/> (request middleware);
/// criteria from <see cref="ToolContext"/> take precedence. The flow scope is an AsyncLocal:
/// a task started within it (<c>Task.Run</c>, a worker created in a request) inherits the criteria of that tenant, while a task from a queue
/// does not have them. In background work for many tenants, pass them in <see cref="ToolContext"/> from the tenant settings.
/// </summary>
public sealed record InjectionGuardCriteria
{
    /// <summary>Maximum number of list entries (longer lists are cut, because the guard's question should stay short).</summary>
    public const int MaxItems = 12;

    /// <summary>Longest entry in characters (longer ones are cut).</summary>
    public const int MaxItemChars = 80;

    private static readonly AsyncLocal<InjectionGuardCriteria?> CurrentValue = new();

    /// <summary>Names of the assistant and forms of addressing it (e.g. its given name, "bot", "chat").</summary>
    public IReadOnlyList<string> AssistantNames { get; init; } = [];

    /// <summary>
    /// Examples of requests to the assistant in the language of the domain, appended as examples to the criterion with names (e.g. "a grade
    /// to a teacher or a parent"). In one measurement, adding an example raised detection from 17/18 to 18/18.
    /// </summary>
    public IReadOnlyList<string> Examples { get; init; } = [];

    /// <summary>Criteria from the current flow (<see cref="Use"/>); null when there are no application criteria.</summary>
    public static InjectionGuardCriteria? Current => CurrentValue.Value;

    /// <summary>Whether the criteria add anything.</summary>
    public bool IsEmpty => Clean(AssistantNames).Count == 0 && Clean(Examples).Count == 0;

    /// <summary>
    /// Sets the criteria until the end of the <c>using</c> block (e.g. in request middleware from the institution's settings); null means no criteria
    /// in this block. The value travels with the flow (AsyncLocal), so parallel requests of different tenants do not mix.
    /// </summary>
    public static IDisposable Use(InjectionGuardCriteria? criteria)
    {
        var previous = CurrentValue.Value;
        CurrentValue.Value = criteria;
        return new Restore(previous);
    }

    /// <summary>Union of criteria (e.g. the application's constant ones and the tenant's) without duplicates; null when both are empty.</summary>
    public static InjectionGuardCriteria? Combine(InjectionGuardCriteria? first, InjectionGuardCriteria? second)
    {
        if (first is null || first.IsEmpty)
        {
            return second is null || second.IsEmpty ? null : second;
        }

        return second is null || second.IsEmpty
            ? first
            : new InjectionGuardCriteria { AssistantNames = [.. first.AssistantNames, .. second.AssistantNames], Examples = [.. first.Examples, .. second.Examples] };
    }

    /// <summary>
    /// Entries ready for the question: without control characters, quotation marks and semicolons (so they cannot close the quote or the criterion), trimmed,
    /// without empty entries and duplicates (case-insensitive), at most <see cref="MaxItems"/> entries of <see cref="MaxItemChars"/> characters.
    /// </summary>
    public static IReadOnlyList<string> Clean(IEnumerable<string>? items)
    {
        if (items is null)
        {
            return [];
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (item is null)
            {
                continue;
            }

            var text = new string(item.Select(c => char.IsControl(c) || c is '"' or '„' or '”' or '“' or ';' ? ' ' : c).ToArray());
            text = string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            if (text.Length > MaxItemChars)
            {
                text = text[..(char.IsHighSurrogate(text[MaxItemChars - 1]) ? MaxItemChars - 1 : MaxItemChars)].TrimEnd();   // without splitting a surrogate pair
            }

            if (text.Length > 0 && seen.Add(text))
            {
                result.Add(text);
                if (result.Count == MaxItems)
                {
                    break;
                }
            }
        }

        return result;
    }

    private sealed class Restore(InjectionGuardCriteria? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                CurrentValue.Value = previous;
            }
        }
    }
}

/// <summary>What to do with a tool result in which the guard detected an attempt to steer the assistant.</summary>
public enum InjectionResponse
{
    /// <summary>The result goes to the model with a warning before the data marker.</summary>
    Warn = 0,

    /// <summary>
    /// Like <see cref="Warn"/>, and until the end of the turn writing tools of a <see cref="Toolbox"/> with this setting do not execute in
    /// <see cref="ToolWriteMode.AutoExecute"/> mode, also when a tool of another <see cref="Toolbox"/> brought the attempt in: the model is
    /// told that the write is waiting for the user's confirmation in the conversation (in <see cref="ToolWriteMode.Suggest"/> mode approval
    /// is required anyway).
    /// </summary>
    WarnAndHoldWrites = 1,

    /// <summary>The result does not go to the model, only the information that the data was withheld.</summary>
    Withhold = 2,
}

/// <summary>
/// What to do when the data guard fails (provider outage, timeout, model unavailable, open circuit breaker).
/// Content rejected during the check (too long, content filter) is not a failure: such a result is always suspicious.
/// </summary>
public enum GuardFailureMode
{
    /// <summary>Default (availability): the result goes to the model unchecked, a warning is logged, writes work.</summary>
    Allow = 0,

    /// <summary>
    /// Cautious mode: the result goes to the model marked as unchecked and suspicious (with a note for the model), and writing tools
    /// of a <see cref="Toolbox"/> with this setting in <see cref="ToolWriteMode.AutoExecute"/> mode do not execute until the end of the turn, also
    /// when the guard of another <see cref="Toolbox"/> failed: they return the refusal
    /// <see cref="Toolbox.GuardFailedWriteMessage"/> and the audit records the hold. In <see cref="ToolWriteMode.Suggest"/> mode
    /// a write waits for the user's approval anyway (as with <see cref="InjectionResponse.WarnAndHoldWrites"/>).
    /// </summary>
    Suspicious = 1,
}

/// <summary>
/// Deterministic policy for writes in a turn that contains untrusted external data (without a decision model
/// and without additional LLM cost). Works alongside <see cref="Toolbox.Guard"/> (does not require it).
/// </summary>
public enum UntrustedDataWritePolicy
{
    /// <summary>Default: the mere presence of untrusted data does not block writes in the same turn.</summary>
    Allow,

    /// <summary>
    /// Deterministically holds writing tools until the end of the current turn when, in this turn, any untrusted tool
    /// (<c>trusted: false</c> in any <see cref="Toolbox"/>, or <see cref="UntrustedData.AsUntrusted"/> alone)
    /// returned a non-empty result (or threw an exception, unless the turn itself was cancelled) or when the application
    /// marked the turn input as untrusted (<see cref="ToolContext.UntrustedInput"/>). In <see cref="Toolbox.For"/> it concerns
    /// <see cref="ToolWriteMode.AutoExecute"/> mode (in <see cref="ToolWriteMode.Suggest"/> a write waits for approval anyway
    /// through <see cref="ApprovalRequiredAIFunction"/>); in a draft session (<c>ForDrafts</c>) it holds both the
    /// <c>AutoExecute</c> execution and the preparation of a <c>Suggest</c> draft, and marks earlier drafts of this turn as <c>Held</c>.
    /// Returns <see cref="Toolbox.UntrustedTurnHeldWriteMessage"/> to the model and records the hold in the audit
    /// (<see cref="Toolbox.UntrustedTurnHeldAuditError"/>); the next user message without untrusted data unblocks writes.
    /// </summary>
    HoldWrites,
}

/// <summary>
/// Guard state of a turn: whether a tool result contained a steering attempt, whether the guard failed or whether untrusted data came in.
/// These are facts of the turn, shared by all its tools; each <see cref="Toolbox"/> applies its own policy to them. The write policy change
/// and version stay with one <see cref="Toolbox"/>. Each reason is separate, because holding writes depends on a different
/// setting and is explained to the model differently. A turn is known from the tool loop context (<see cref="CurrentTurn"/>), so
/// a list used in several turns does not block writes permanently. Outside any tool loop the turn is not known: the state then concerns
/// one tool list (<see cref="Toolbox.For"/>) and other lists do not see it.
/// </summary>
/// <param name="perTurn">False: one state for the whole life of this object (a draft session, a durable run, a turn of the Ziarno loop).</param>
/// <param name="turnFacts">Facts shared with other states of the same turn; only with <paramref name="perTurn"/> false.</param>
internal sealed class InjectionState(bool perTurn = true, InjectionState? turnFacts = null)
{
    private InjectionState? _turnFacts = turnFacts;
    private InjectionState[] _joined = [];

    private const int Detected = 1;
    private const int GuardFailed = 2;
    private const int UntrustedDataSeen = 4;
    private const int PolicyChanged = 8;
    private const int Facts = Detected | GuardFailed | UntrustedDataSeen;

    /// <summary>Facts of turns in a tool loop other than Ziarno's (for example a plain <see cref="FunctionInvokingChatClient"/>).</summary>
    private static readonly ConditionalWeakTable<object, InjectionState> FactsByTurn = new();

    private sealed class TurnSlot
    {
        public int Flags;
        public string? ObservedPolicyVersion;
    }

    private readonly ConditionalWeakTable<object, TurnSlot> _turns = new();
    private readonly TurnSlot _global = new();

    public bool PerTurn => perTurn;

    public bool IsDetected(object? turn) => (Flags(turn) & Detected) != 0;

    public bool IsGuardFailed(object? turn) => (Flags(turn) & GuardFailed) != 0;

    public bool HasUntrustedData(object? turn) => (Flags(turn) & UntrustedDataSeen) != 0;

    public bool IsPolicyChanged(object? turn) => (Flags(turn) & PolicyChanged) != 0;

    public string? GetObservedPolicyVersion(object? turn) =>
        !perTurn || turn is null
            ? Volatile.Read(ref _global.ObservedPolicyVersion)
            : _turns.TryGetValue(turn, out var slot) ? Volatile.Read(ref slot.ObservedPolicyVersion) : null;

    /// <summary>Restores durable latches from previous steps of a run (e.g. of a durable agent run).</summary>
    public void Seed(bool detected, bool guardFailed, bool untrustedData, bool policyChanged, string? observedPolicyVersion)
    {
        if (detected) Mark(null, Detected);
        if (guardFailed) Mark(null, GuardFailed);
        if (untrustedData) Mark(null, UntrustedDataSeen);
        if (policyChanged) Mark(null, PolicyChanged);
        if (observedPolicyVersion is not null)
        {
            Interlocked.CompareExchange(ref _global.ObservedPolicyVersion, observedPolicyVersion, null);
        }
    }

    public void MarkDetected(object? turn) => Mark(turn, Detected);

    public void MarkGuardFailed(object? turn) => Mark(turn, GuardFailed);

    public void MarkUntrustedData(object? turn) => Mark(turn, UntrustedDataSeen);

    public void MarkPolicyChanged(object? turn) => Mark(turn, PolicyChanged);

    /// <summary>
    /// When the caller uses <see cref="ToolContext.WritePolicyVerifierAsync"/> without an explicit <see cref="ToolContext.WritePolicyVersion"/>,
    /// latches the first policy version observed in this turn and rejects later drift (e.g. v1 → v2).
    /// </summary>
    public bool TryMatchOrLatchPolicyVersion(object? turn, string version)
    {
        var slot = GetOrCreateSlot(turn);
        var existing = Volatile.Read(ref slot.ObservedPolicyVersion);
        if (existing is null)
        {
            existing = Interlocked.CompareExchange(ref slot.ObservedPolicyVersion, version, null) ?? version;
        }

        return string.Equals(existing, version, StringComparison.Ordinal);
    }

    /// <summary>Records untrusted data brought in by a tool outside every <see cref="Toolbox"/>; without a tool loop there is no turn to record it in.</summary>
    public static void MarkUntrustedDataInTurn(AIFunctionArguments arguments) => FactsOfTurn(arguments)?.MarkUntrustedData(null);

    /// <summary>
    /// Shares the facts of the turn in which a tool of a draft session runs: the session has its own state from before that turn. The facts of every
    /// joined turn stay shared, because a tool of the outer turn can bring in data after a nested turn.
    /// </summary>
    public void JoinTurn(AIFunctionArguments arguments)
    {
        if (FactsOfTurn(arguments) is not { } facts)
        {
            return;
        }

        lock (_global)
        {
            if (!_joined.Contains(facts))
            {
                Volatile.Write(ref _joined, [.. _joined, facts]);
            }

            Volatile.Write(ref _turnFacts, facts);
        }
    }

    private static InjectionState? FactsOfTurn(AIFunctionArguments arguments) =>
        ToolTurnState.Current(arguments) is { } active ? active.TurnFacts : CurrentTurn() is { } turn ? FactsOf(turn) : null;

    private static InjectionState FactsOf(object turn) => FactsByTurn.GetValue(turn, static _ => new InjectionState(perTurn: false));

    private int Flags(object? turn)
    {
        if (!perTurn || turn is null)
        {
            var flags = Volatile.Read(ref _global.Flags) | (Volatile.Read(ref _turnFacts)?.Flags(null) ?? 0);
            foreach (var joined in Volatile.Read(ref _joined))
            {
                flags |= joined.Flags(null);
            }

            return flags;
        }

        var own = _turns.TryGetValue(turn, out var slot) ? Volatile.Read(ref slot.Flags) : 0;
        return FactsByTurn.TryGetValue(turn, out var facts) ? own | facts.Flags(null) : own;
    }

    private void Mark(object? turn, int flag)
    {
        if ((flag & Facts) == 0)
        {
            Interlocked.Or(ref GetOrCreateSlot(turn).Flags, flag);
        }
        else if ((perTurn && turn is not null ? FactsOf(turn) : Volatile.Read(ref _turnFacts)) is { } facts)
        {
            facts.Mark(null, flag);
        }
        else
        {
            Interlocked.Or(ref _global.Flags, flag);
        }
    }

    private TurnSlot GetOrCreateSlot(object? turn) =>
        !perTurn || turn is null ? _global : _turns.GetOrCreateValue(turn);

    /// <summary>
    /// What identifies the current turn of the tool loop: the user message that started it or, in a history without one, the message list that the loop
    /// keeps through all its rounds. Null outside the loop.
    /// </summary>
    public static object? CurrentTurn()
    {
        if (FunctionInvokingChatClient.CurrentContext?.Messages is not { } messages)
        {
            return null;
        }

        var list = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        var turn = ChatTurns.LastUserTurn(list);
        return turn < 0 ? messages : list[turn];
    }
}
