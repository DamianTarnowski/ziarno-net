using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Activities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Ziarno.Providers;

namespace Ziarno.Tools;

/// <summary>Why a turn with <see cref="ToolErrorMode.Fail"/> ended with an exception (<see cref="ToolCallException.Reason"/>).</summary>
public enum ToolCallFailure
{
    /// <summary>
    /// The model called a tool that is not part of the call, or another one than the function required by <see cref="ChatOptions.ToolMode"/>.
    /// </summary>
    Unknown,

    /// <summary>
    /// The arguments do not match the tool schema (unreadable JSON, a missing required argument, an extra argument, a wrong type or a value
    /// outside the list, at the first level of the schema; for generated tools also errors of their own readers before the callback).
    /// </summary>
    InvalidArguments,

    /// <summary>The tool threw an exception.</summary>
    ToolException,

    /// <summary>
    /// Several calls in one round although the request had <see cref="ChatOptions.AllowMultipleToolCalls"/> = false; only with
    /// <see cref="TaskOptions.FailOnParallelToolCalls"/> (off by default, because Gemini does not honor the flag).
    /// </summary>
    ParallelCalls,
}

/// <summary>
/// A turn aborted by an invalid tool call in the no-second-chance mode (<see cref="TaskOptions.ToolErrors"/> =
/// <see cref="ToolErrorMode.Fail"/>). The message and the properties contain no argument values and no tool result (application logs
/// must not contain user data). There is no inner exception either, because its message could quote the arguments; only
/// the type name is kept (<see cref="ToolExceptionType"/>). The history needs no cleanup: the application discards the whole turn.
/// <para>
/// This is a separate type and not <see cref="LlmException"/>: it is not a provider error but a tool contract broken by the model. It must not
/// enter retries or failover (these are driven by the kind of <see cref="LlmException"/>), and an application handles it differently from
/// a model outage (for example as a protocol error instead of "provider unavailable").
/// </para>
/// </summary>
public sealed class ToolCallException : Exception
{
    public ToolCallException(string task, string? toolName, ToolCallFailure reason, int round, string? toolExceptionType = null)
        : base(Describe(task, Shorten(toolName), reason, round, toolExceptionType))
    {
        Task = task;
        ToolName = Shorten(toolName);
        Reason = reason;
        Round = round;
        ToolExceptionType = toolExceptionType;
    }

    /// <summary>Task from the configuration.</summary>
    public string Task { get; }

    /// <summary>Tool name from the model's call (for an unknown tool, the name the model gave, shortened to 64 characters).</summary>
    public string? ToolName { get; }

    public ToolCallFailure Reason { get; }

    /// <summary>
    /// Tool loop round, counted from 1 (the first model response in the turn = 1); 0 means a call approved in <c>Suggest</c> mode,
    /// checked at the start of the turn, before the first round.
    /// </summary>
    public int Round { get; }

    /// <summary>Type of the tool's exception for <see cref="ToolCallFailure.ToolException"/> (for example <c>InvalidOperationException</c>), without the message.</summary>
    public string? ToolExceptionType { get; }

    private static string? Shorten(string? name) => name is { Length: > 64 } ? name[..64] + "…" : name;

    private static string Describe(string task, string? tool, ToolCallFailure reason, int round, string? exceptionType)
    {
        var what = reason switch
        {
            ToolCallFailure.Unknown => "unknown tool",
            ToolCallFailure.InvalidArguments => "arguments do not match the schema",
            ToolCallFailure.ToolException => $"tool exception ({exceptionType ?? "?"})",
            ToolCallFailure.ParallelCalls => "several calls in one round despite AllowMultipleToolCalls = false",
            _ => reason.ToString(),
        };
        return $"Ziarno ({task}): {what}: '{tool}' in round {round}. The turn was aborted (ToolErrors: Fail).";
    }
}

/// <summary>Tool loop settings of a task.</summary>
internal sealed record ToolLoopSettings(string Task, int MaxRounds, int? MaxCalls, bool Strict, bool FailOnParallel = false, int? MaxWriteCalls = null)
{
    /// <summary>Final round note from <see cref="ZiarnoKeys.FinalRoundNote"/> in the call; null means the default one.</summary>
    public string? FinalRoundNote { get; init; }
}

/// <summary>The Toolbox counts a write itself, after the guard; the loop does not count again the GeneratedAIFunction hidden under it.</summary>
internal interface IToolWriteLimitBoundary { }

/// <summary>
/// State of one tool loop turn: rounds, executed calls, calls over the limit (assigned in the order of the model
/// response, before anything runs), whether the current round is the final one (without tools), and the no-second-chance failure.
/// The loop (<see cref="ToolLoopChatClient"/>) creates it at the start of the turn and passes it to the round
/// layer (<see cref="ToolRoundChatClient"/>) in <see cref="ChatOptions.AdditionalProperties"/>. The MEAI loop carries these through
/// all rounds even when it clones the options; the round layer removes the entry, so it never reaches the provider, traces or records.
/// </summary>
internal sealed class ToolTurnState(
    ToolLoopSettings settings,
    IList<AITool>? tools,
    bool executesTools = true,
    OnDemandToolSession? onDemand = null,
    IReadOnlyList<AITool>? extraNonFunctionTools = null)
{
    internal const string Key = "ziarno.tool_turn";
    private static readonly object InvocationKey = new();
    private static readonly AsyncLocal<CoveredWrite?> OuterWrite = new();

    private static readonly AITool ApprovalsPossible = new ApprovalRequiredAIFunction(
        AIFunctionFactory.Create(static () => "", new AIFunctionFactoryOptions { Name = "ziarno_approvals_possible" }));

    // By call object: some servers repeat an identifier in the next round, or leave it empty for every call.
    private readonly HashSet<FunctionCallContent> _overLimit = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<FunctionCallContent, string> _notRequired = new(ReferenceEqualityComparer.Instance);
    private readonly ConditionalWeakTable<Toolbox, InjectionState> _injections = new();
    private HashSet<string>? _offeredInCurrentRound;
    private int _executed;
    private int _writeAttempts;
    private int _round = -1;
    private int _finalRounds;
    private volatile bool _finalRound;
    private Exception? _failure;

    public ToolLoopSettings Settings => settings;

    /// <summary>Untrusted data, a detected injection and a guard failure in this turn, whichever tool brought them in.</summary>
    public InjectionState TurnFacts { get; } = new(perTurn: false);

    /// <summary>Optional session of on-demand tools for this turn.</summary>
    public OnDemandToolSession? OnDemand => onDemand;

    /// <summary>Additional non-function tools from the caller's options (for example HostedWebSearchTool), kept in the on-demand session.</summary>
    public IReadOnlyList<AITool>? ExtraNonFunctionTools => extraNonFunctionTools;

    /// <summary>
    /// The MEAI loop executes tools in this turn (false: declarations only, the application runs its own loop). Only then does the round layer
    /// mark calls from a response that ended with a content filter as not to be executed.
    /// </summary>
    public bool ExecutesTools => executesTools;

    /// <summary>Tools from the call (the MEAI loop removes them in its last round; they stay here to be restored).</summary>
    public IList<AITool>? Tools => tools;

    /// <summary>Calls that have run (or are running) in this turn.</summary>
    public int Executed => Volatile.Read(ref _executed);

    /// <summary>Used slots of the write limit, including failed attempts and results replayed from the journal.</summary>
    public int WriteAttempts => Volatile.Read(ref _writeAttempts);

    public int Round => Volatile.Read(ref _round);

    /// <summary>The current round was sent with <c>tool_choice: none</c> (round or call limit).</summary>
    public bool FinalRound
    {
        get => _finalRound;
        set => _finalRound = value;
    }

    /// <summary>Index of the last round of the MEAI loop; it runs no calls from that one.</summary>
    public int LastLoopRound { get; init; } = int.MaxValue;

    /// <summary>Calls that somebody approved, by identifier and name.</summary>
    public IReadOnlySet<(string CallId, string Name)> Approved { get; init; } = new HashSet<(string, string)>();

    /// <summary>The application forbade calls in this turn (<see cref="ChatToolMode.None"/>).</summary>
    public bool CallsForbidden { get; set; }

    /// <summary>The function required by the application that the model has not called in this turn yet.</summary>
    public string? PendingRequiredFunction { get; set; }

    /// <summary>How many rounds were sent with <c>tool_choice: none</c> (more than one: the model ignored <c>none</c>).</summary>
    public int FinalRounds => Volatile.Read(ref _finalRounds);

    /// <summary>The turn already has a no-second-chance failure; further calls (from the same round) do not run.</summary>
    public bool Failed => Volatile.Read(ref _failure) is not null;

    public int NextRound() => Interlocked.Increment(ref _round);

    public void CountFinalRound() => Interlocked.Increment(ref _finalRounds);

    public int CountExecution() => Interlocked.Increment(ref _executed);

    /// <summary>Reservation right before a write attempt, shared by all rounds and parallel tools of this turn.</summary>
    public bool TryCountWrite()
    {
        if (settings.MaxWriteCalls is not { } max)
        {
            return true;
        }

        while (true)
        {
            var used = Volatile.Read(ref _writeAttempts);
            if (used >= max)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _writeAttempts, used + 1, used) == used)
            {
                return true;
            }
        }
    }

    /// <summary>Marks of calls apply to one round.</summary>
    public void ClearMarks()
    {
        lock (_overLimit)
        {
            _overLimit.Clear();
        }

        lock (_notRequired)
        {
            _notRequired.Clear();
        }
    }

    /// <summary>A call over the limit: it will not run, and the model receives a limit notice.</summary>
    public void MarkOverLimit(FunctionCallContent call)
    {
        lock (_overLimit)
        {
            _overLimit.Add(call);
        }
    }

    public bool IsOverLimit(FunctionCallContent call)
    {
        lock (_overLimit)
        {
            return _overLimit.Contains(call);
        }
    }

    /// <summary>A call of another function than the required one: it will not run, and the model is told which function it has to call.</summary>
    public void MarkNotRequired(FunctionCallContent call, string requiredFunction)
    {
        lock (_notRequired)
        {
            _notRequired[call] = requiredFunction;
        }
    }

    public string? RequiredInstead(FunctionCallContent call)
    {
        lock (_notRequired)
        {
            return _notRequired.GetValueOrDefault(call);
        }
    }

    public void Fail(Exception failure) => Interlocked.CompareExchange(ref _failure, failure, null);

    public void ThrowIfFailed()
    {
        if (Volatile.Read(ref _failure) is { } failure)
        {
            throw failure;
        }
    }

    /// <summary>
    /// Guard state for a given <see cref="Toolbox"/> instance in the current turn: its own write policy version and the facts of the turn
    /// (<see cref="TurnFacts"/>), which all tools share. The state survives even when an application layer builds a fresh <see cref="Toolbox.For"/>
    /// between rounds or calls of the same turn.
    /// </summary>
    public InjectionState InjectionFor(Toolbox owner) =>
        _injections.GetValue(owner, _ => new InjectionState(perTurn: false, TurnFacts));

    /// <summary>Stores the names of the functions offered to the model in the current round of an on-demand session.</summary>
    public void SetOfferedTools(IList<AITool>? offered)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (offered is not null)
        {
            for (var i = 0; i < offered.Count; i++)
            {
                if (offered[i] is AIFunctionDeclaration decl)
                {
                    set.Add(decl.Name);
                }
            }
        }

        Volatile.Write(ref _offeredInCurrentRound, set);
    }

    public bool IsOfferedInCurrentRound(string toolName)
    {
        var offered = Volatile.Read(ref _offeredInCurrentRound);
        return offered is null || offered.Contains(toolName);
    }

    /// <summary>A tool of the on-demand session that the model called without opening its group.</summary>
    public bool IsUnloaded(string toolName) => onDemand is not null && !IsOfferedInCurrentRound(toolName) && onDemand.IsAuthorized(toolName);

    /// <summary>
    /// Builds the authoritative tool list for the MEAI execution loop in the current round of an on-demand session:
    /// the offered tools (with the real <see cref="ApprovalRequiredAIFunction"/>) and, only in
    /// <see cref="ToolErrorMode.Model"/> mode with executed tools, lightweight guard functions for the session functions
    /// that are not loaded (without <see cref="ApprovalRequiredAIFunction"/>, so that an attempt to call an unloaded write in
    /// <see cref="ToolWriteMode.Suggest"/> mode does not raise an approval request). Never sent to the provider.
    /// </summary>
    public IList<AITool> BuildLoopTools(IList<AITool> offered)
    {
        var list = new List<AITool>(offered);
        if (onDemand is null || !executesTools)
        {
            return list;
        }

        // In a stream the MEAI loop decides before a round whether any tool can need an approval, and a group loaded in that round comes too late:
        // its writes would run without asking anyone.
        if (!list.Any(ToolRoundChatClient.NeedsApproval) && onDemand.AuthorizedToolsInternal.Any(ToolRoundChatClient.NeedsApproval))
        {
            list.Add(ApprovalsPossible);
        }

        if (settings.Strict)
        {
            return list;
        }

        var offeredNames = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < offered.Count; i++)
        {
            if (offered[i] is AIFunctionDeclaration decl)
            {
                offeredNames.Add(decl.Name);
            }
        }

        foreach (var candidate in onDemand.AuthorizedToolsInternal)
        {
            if (candidate is AIFunction fn && offeredNames.Add(fn.Name))
            {
                list.Add(onDemand.CreateUnloadedGuardFunction(fn.Name));
            }
        }

        return list;
    }

    public static ToolTurnState? From(ChatOptions? options) =>
        options?.AdditionalProperties?.TryGetValue(Key, out var value) == true ? value as ToolTurnState : null;

    /// <summary>State for the Toolbox wrapper, outside the argument schema, the transport and the audit/journal data.</summary>
    public static ToolTurnState? From(AIFunctionArguments arguments) =>
        arguments.Context?.TryGetValue(InvocationKey, out var value) == true ? value as ToolTurnState : null;

    /// <summary>The turn in which a function runs, also when a wrapper called it with other arguments.</summary>
    public static ToolTurnState? Current(AIFunctionArguments arguments) =>
        From(arguments) ?? From(FunctionInvokingChatClient.CurrentContext?.Options);

    /// <summary>
    /// Arguments good enough for the no-second-chance mode. An unresolved placeholder is refused only where the loop runs the tool:
    /// the application's own loop can still restore it.
    /// </summary>
    public bool ArgumentsValid(AIFunctionDeclaration function, FunctionCallContent call) =>
        ToolArguments.IsValid(function, call) && !(executesTools && ToolArguments.IsUnreadable(call));

    /// <summary>The state is valid only during execution: shared arguments do not carry the limit over to the next turn.</summary>
    public IDisposable AttachInvocation(AIFunctionArguments arguments)
    {
        var context = arguments.Context ??= new Dictionary<object, object?>();
        var hadPrevious = context.TryGetValue(InvocationKey, out var previous);
        context[InvocationKey] = this;
        return new InvocationScope(context, hadPrevious, previous);
    }

    /// <summary>
    /// The slot in the limit for a write from a Toolbox. A tool of one Toolbox added to another one is one write, however many of them it goes
    /// through. A tool that calls a write in its own code shares its slot only with the first one, and only from another Toolbox: a tool that
    /// writes several times inside, or calls the writes of its own Toolbox, takes a slot for every next one.
    /// </summary>
    /// <param name="write">The function of the Toolbox that is about to write.</param>
    /// <param name="owner">Its Toolbox.</param>
    /// <param name="counted">Whether the write took a slot of its own.</param>
    public bool TryStartWrite(AIFunction write, object owner, out bool counted)
    {
        counted = false;
        return OuterWrite.Value?.TryTake(this, write, owner) == true || (counted = TryCountWrite());
    }

    /// <summary>
    /// While a write runs, passes its slot to the write inside. It follows the flow of the call and not the arguments, because a wrapper of the
    /// application can call the write with its own.
    /// </summary>
    /// <param name="owner">The Toolbox of the write that runs.</param>
    /// <param name="wrapped">The Toolbox function that it wraps: the slot is for this one only.</param>
    /// <param name="counted">Whether the write took a slot of its own. A shared slot goes only to a wrapped function.</param>
    public IDisposable? CoverInnerWrite(object owner, object? wrapped, bool counted) =>
        settings.MaxWriteCalls is null || (wrapped is null && !counted) ? null : new CoveredWrite(this, owner, wrapped);

    private sealed class CoveredWrite : IDisposable
    {
        private readonly ToolTurnState _turn;
        private readonly object _owner;
        private readonly object? _wrapped;
        private readonly CoveredWrite? _previous = OuterWrite.Value;
        private int _taken;

        public CoveredWrite(ToolTurnState turn, object owner, object? wrapped)
        {
            _turn = turn;
            _owner = owner;
            _wrapped = wrapped;
            OuterWrite.Value = this;
        }

        /// <summary>An agent loop started in a tool has its own turn and its own limit, so it does not take a slot of another one.</summary>
        public bool TryTake(ToolTurnState turn, AIFunction write, object owner) =>
            ReferenceEquals(turn, _turn) && (_wrapped is null ? !ReferenceEquals(owner, _owner) : ReferenceEquals(write, _wrapped))
            && Interlocked.Exchange(ref _taken, 1) == 0;

        public void Dispose()
        {
            Volatile.Write(ref _taken, 1);   // a write started in the background that comes late takes its own slot
            OuterWrite.Value = _previous;
        }
    }

    private sealed class InvocationScope(IDictionary<object, object?> context, bool hadPrevious, object? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (hadPrevious)
            {
                context[InvocationKey] = previous;
            }
            else
            {
                context.Remove(InvocationKey);
            }
        }
    }

    /// <summary>Turn options with the state attached (a copy; the caller's object stays unchanged).</summary>
    public ChatOptions Attach(ChatOptions? options, IList<AITool>? loopToolsOverride = null)
    {
        var copy = options?.Clone() ?? new ChatOptions();
        if (loopToolsOverride is not null)
        {
            copy.Tools = loopToolsOverride;
        }

        var props = copy.AdditionalProperties ??= [];
        props.Remove(OnDemandToolSession.OptionKey);
        props[Key] = this;
        return copy;
    }

    public static bool HasFunctions(IList<AITool>? tools) => tools?.Any(t => t is AIFunctionDeclaration) == true;
}

/// <summary>
/// Ziarno tool loop: the MEAI <see cref="FunctionInvokingChatClient"/> (approvals, parallel execution and streaming unchanged)
/// with hard turn limits. <see cref="TaskOptions.MaxToolCalls"/>: the first calls within the limit run, in the order of the model
/// response, and the excess ones do not (the model gets <see cref="LimitNotice"/>, also in the no-second-chance mode, because a limit is not
/// a model error). The final round after the round or call limit is sent with
/// <c>tool_choice: none</c> and with the tool definitions (the <see cref="ToolRoundChatClient"/> layer under the loop) instead of removing
/// the tools, as MEAI does in its last iteration. In the no-second-chance mode (<see cref="ToolErrorMode.Fail"/>)
/// an unknown tool, invalid arguments or a tool exception end the turn with <see cref="ToolCallException"/> before the model sees
/// "Error: Function failed.".
/// </summary>
internal sealed partial class ToolLoopChatClient : FunctionInvokingChatClient
{
    /// <summary>Result of a call over the limit (the tool did not run): the model should answer with what it already knows.</summary>
    internal static string LimitNotice =>
        (ZiarnoTexts.Polish
            ? "Limit wywołań narzędzi w tej turze został wyczerpany — to wywołanie nie zostało wykonane. Odpowiedz użytkownikowi na podstawie dotychczasowych wyników."
            : "The tool call limit for this turn has been reached, so this call was not executed. Answer the user based on the results you already have.");

    /// <summary>Result of a call withheld in an earlier turn (<see cref="ToolRoundChatClient.AnswerWithheld"/>).</summary>
    internal static string NotExecutedNotice =>
        ZiarnoTexts.Polish ? "To wywołanie nie zostało wykonane." : "This call was not executed.";

    /// <summary>
    /// Result of a call with unreadable arguments (the parser set <c>FunctionCallContent.Exception</c> or left the raw
    /// text under <see cref="ZiarnoKeys.RawToolArguments"/>), or with blank text for a tool with parameters: the tool did not run. MEAI
    /// would run it with empty arguments.
    /// </summary>
    internal static string InvalidArgumentsNotice =>
        (ZiarnoTexts.Polish
            ? "Błąd: argumenty tego wywołania nie są poprawnym obiektem JSON — narzędzie nie zostało wykonane. Jeśli nadal jest potrzebne, wywołaj je ponownie z poprawnymi argumentami (wyślij {}, jeśli nie podajesz żadnych)."
            : "Error: the arguments of this call are not a valid JSON object, so the tool was not executed. If you still need it, call it again with valid arguments (send {} for no arguments).");

    /// <summary>
    /// Result of a call of another function than the one required by <see cref="ChatOptions.ToolMode"/> (the tool did not run). Not every
    /// provider can force a function (Ollama, some Claude models), so the loop has to check what the model called.
    /// </summary>
    internal static string RequiredFunctionNotice(string required) =>
        (ZiarnoTexts.Polish
            ? $"To wywołanie nie zostało wykonane: w tym kroku wymagane jest wywołanie funkcji {required}. Wywołaj najpierw {required}."
            : $"This call was not executed: this step requires a call to the function {required}. Call {required} first.");

    /// <summary>Result of a call that <see cref="ToolArguments.SchemaRefusal"/> stopped because of its argument names (the tool did not run).</summary>
    /// <param name="accepted">Names from the tool's schema.</param>
    /// <param name="unknown">Names from the call, only when detailed errors are allowed.</param>
    internal static string UnknownArgumentsNotice(string accepted, string? unknown) =>
        (ZiarnoTexts.Polish
            ? $"Błąd: wywołanie ma argument, którego to narzędzie nie przyjmuje{(unknown is null ? "" : $" ({unknown})")}, a brakuje w nim innego — narzędzie nie zostało wykonane. Przyjmowane argumenty: {accepted}. Wywołaj je ponownie, używając dokładnie tych nazw."
            : $"Error: the call has an argument that this tool does not accept{(unknown is null ? "" : $" ({unknown})")} and lacks another one, so the tool was not executed. Accepted arguments: {accepted}. Call it again with exactly these names.");

    /// <summary>Result of a call that needs an approval and has no value for a required argument (nobody was asked and the tool did not run).</summary>
    internal static string MissingArgumentNotice(string argument) =>
        (ZiarnoTexts.Polish
            ? $"Błąd: w wywołaniu brakuje wymaganego argumentu „{argument}” — narzędzie nie zostało wykonane. Wywołaj je ponownie ze wszystkimi wymaganymi argumentami."
            : $"Error: the call lacks the required argument \"{argument}\", so the tool was not executed. Call it again with all required arguments.");

    /// <summary>Result of a call that needs an approval and has a value that the tool cannot read (nobody was asked and the tool did not run).</summary>
    internal static string UnreadableValueNotice =>
        (ZiarnoTexts.Polish
            ? "Błąd: argumenty tego wywołania nie pasują do schematu narzędzia — narzędzie nie zostało wykonane. Wywołaj je ponownie z wartościami zgodnymi ze schematem."
            : "Error: the arguments of this call do not match the tool's schema, so the tool was not executed. Call it again with values that match the schema.");

    /// <summary>Result of a call that <see cref="ToolArguments.SchemaRefusal"/> stopped because of an undefined enum number (the tool did not run).</summary>
    internal static string UndefinedValueNotice(string argument) =>
        (ZiarnoTexts.Polish
            ? $"Błąd: argument „{argument}” ma wartość spoza listy dozwolonych wartości — narzędzie nie zostało wykonane. Wywołaj je ponownie z wartością ze schematu narzędzia."
            : $"Error: argument \"{argument}\" has a value outside its list of allowed values, so the tool was not executed. Call it again with a value from the tool's schema.");

    /// <summary>Result of a call that <see cref="ToolArguments.SchemaRefusal"/> stopped because of a number that is infinity in its type (the tool did not run).</summary>
    internal static string TooLargeNumberNotice(string argument) =>
        (ZiarnoTexts.Polish
            ? $"Błąd: argument „{argument}” ma liczbę spoza zakresu swojego typu — narzędzie nie zostało wykonane. Wywołaj je ponownie z mniejszą liczbą."
            : $"Error: argument \"{argument}\" has a number outside the range of its type, so the tool was not executed. Call it again with a smaller number.");

    /// <summary>The write-only limit does not block reads and does not switch the round to tool_choice: none.</summary>
    internal static string WriteLimitNotice =>
        (ZiarnoTexts.Polish
            ? "Limit zapisów w tej turze został wyczerpany — to wywołanie nie zostało wykonane. Możesz dalej korzystać z narzędzi odczytujących."
            : "The write limit for this turn has been reached, so this call was not executed. You can still use the read tools.");

    private readonly ToolLoopSettings _settings;
    private readonly ILogger _logger;
    private readonly IServiceProvider? _services;

    public ToolLoopChatClient(IChatClient innerClient, ToolLoopSettings settings, ILoggerFactory? loggerFactory, IServiceProvider? services)
        : base(innerClient, new SpanErrorLoggerFactory(loggerFactory ?? NullLoggerFactory.Instance), services)
    {
        _settings = settings;
        _services = services;
        _logger = loggerFactory?.CreateLogger("Ziarno.Tools") ?? NullLogger.Instance;

        // A safeguard, not a limit: the round layer sends the final round (tool_choice: none) at index MaxRounds, which gives as many
        // requests as MEAI alone would. MEAI iteration MaxRounds + 1 happens only when the model calls a tool despite
        // tool_choice: none (the calls then get LimitNotice), and it ends the loop.
        MaximumIterationsPerRequest = settings.MaxRounds >= int.MaxValue - 1 ? int.MaxValue : settings.MaxRounds + 1;

        // The rounds are limited already. The MEAI limit of consecutive errors would end the turn with the exception of the tool, although
        // ToolErrorMode.Model promises that the model gets it.
        MaximumConsecutiveErrorsPerRequest = int.MaxValue;
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var history = OneAnswerPerApproval(messages as IList<ChatMessage> ?? [.. messages]);
        var (state, loopTools, declarationsOnly) = BeginTurn(history, options);
        CheckApprovals(state, history, options);
        var response = declarationsOnly   // the application runs its own loop: one round, without the "not found" response
            ? await InnerClient.GetResponseAsync(history, state.Attach(options, loopTools), cancellationToken).ConfigureAwait(false)
            : await base.GetResponseAsync(history, state.Attach(options, loopTools), cancellationToken).ConfigureAwait(false);
        state.ThrowIfFailed();
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var history = OneAnswerPerApproval(messages as IList<ChatMessage> ?? [.. messages]);
        var (state, loopTools, declarationsOnly) = BeginTurn(history, options);
        CheckApprovals(state, history, options);
        var updates = declarationsOnly   // the application runs its own loop: one round, without the "not found" response
            ? InnerClient.GetStreamingResponseAsync(history, state.Attach(options, loopTools), cancellationToken)
            : base.GetStreamingResponseAsync(history, state.Attach(options, loopTools), cancellationToken);
        await foreach (var update in updates.ConfigureAwait(false))
        {
            // A failure recorded while running a tool: checked before the update with the "Error: …" result that would follow it.
            state.ThrowIfFailed();
            yield return update;
        }

        state.ThrowIfFailed();
    }

    private (ToolTurnState State, IList<AITool>? LoopTools, bool DeclarationsOnly) BeginTurn(IList<ChatMessage> history, ChatOptions? options)
    {
        var onDemand = OnDemandToolSession.From(options);
        var extraNonFunctions = onDemand?.ExtractExtraNonFunctionTools(options?.Tools);
        var effectiveTools = onDemand is not null ? onDemand.AllTools : options?.Tools;
        // Raw requests can supply their own tool declarations. With no executable catalog the application handles the call.
        var declarationsOnly = DeclarationsOnly(effectiveTools) || (options?.RawRepresentationFactory is not null
            && effectiveTools is not { Count: > 0 } && AdditionalTools?.Any(static tool => tool is AIFunction) != true);
        var done = history.SelectMany(static m => m.Contents).OfType<FunctionResultContent>().Select(static r => r.CallId).ToHashSet(StringComparer.Ordinal);
        var state = new ToolTurnState(
            SettingsFor(options),
            effectiveTools,
            executesTools: !declarationsOnly,
            onDemand: onDemand,
            extraNonFunctionTools: extraNonFunctions)
        {
            LastLoopRound = MaximumIterationsPerRequest,

            // An approval is for one call: when that call has its result, it allows nothing more.
            Approved = history.SelectMany(static m => m.Contents).OfType<ToolApprovalResponseContent>().Where(static r => r.Approved)
                .Select(static r => r.ToolCall).OfType<FunctionCallContent>().Where(c => !done.Contains(c.CallId)).Select(static c => (c.CallId, c.Name)).ToHashSet(),
        };

        IList<AITool>? loopTools = null;
        if (onDemand is not null)
        {
            var initialOffered = onDemand.OfferedToolsCore(history, options?.ToolMode, extraNonFunctions);
            state.SetOfferedTools(initialOffered);
            loopTools = state.BuildLoopTools(initialOffered);
        }

        return (state, loopTools, declarationsOnly);
    }

    /// <summary>
    /// Turn settings: the round limit from <see cref="ZiarnoKeys.MaxToolRounds"/> in the call options applies only when it is lower than the task
    /// limit and at least 1; otherwise the task limit applies. The <see cref="FunctionInvokingChatClient.MaximumIterationsPerRequest"/> safeguard
    /// stays at the task value, because the round layer sends the final round with <c>tool_choice: none</c> at the lower limit anyway.
    /// </summary>
    private ToolLoopSettings SettingsFor(ChatOptions? options)
    {
        var settings = options?.AdditionalProperties?.TryGetValue(ZiarnoKeys.MaxToolRounds, out var value) == true
            && value is int rounds && rounds >= 1 && rounds < _settings.MaxRounds
            ? _settings with { MaxRounds = rounds }
            : _settings;

        // Final round note in the language of the conversation: text from the call; empty or of another type means the default one.
        return options?.AdditionalProperties?.TryGetValue(ZiarnoKeys.FinalRoundNote, out var note) == true
            && ZiarnoKeys.AsText(note) is { } text
            ? settings with { FinalRoundNote = text }
            : settings;
    }

    /// <summary>
    /// Tool declarations only (<see cref="AIFunctionDeclaration"/> without executable <see cref="AIFunction"/>, also in
    /// <see cref="FunctionInvokingChatClient.AdditionalTools"/>): the application has its own tool loop and returns the results to the model itself.
    /// Then there is one model round without the MEAI loop; otherwise MEAI answered a call of an unlisted tool
    /// ("Error: Requested function … not found.", <c>TerminateOnUnknownCalls = false</c>) and added an extra round in the middle of
    /// the application's round. The round layer under the loop works as usual (<see cref="ToolErrorMode.Fail"/> throws on an unknown tool).
    /// With at least one executable application tool the MEAI loop is unchanged. The discovery tool of <see cref="OnDemandToolSession"/>
    /// does not turn a declarations-only catalog into an executable loop.
    /// </summary>
    private bool DeclarationsOnly(IList<AITool>? tools) =>
        tools is { Count: > 0 }
        && tools.Any(t => t is AIFunctionDeclaration && !OnDemandToolSession.IsDiscoveryTool(t))
        && !tools.Any(t => t is AIFunction && !OnDemandToolSession.IsDiscoveryTool(t))
        && AdditionalTools?.Any(t => t is AIFunction) != true;

    /// <summary>
    /// One answer for every request for an approval, in the conversation of this turn only. The MEAI loop runs the call once for every approval it
    /// finds (a double click, a form sent twice), so only one answer stays, and a rejection wins. A request that the user passed over by
    /// writing something else counts as rejected; without an answer every later turn would throw. An approval that comes after the model has
    /// answered that message is too late: the model has been told, and has told the user, that the call did not run.
    /// When a late answer is the only content, give the model a notice so the conversation still ends with a user message.
    /// </summary>
    private static IList<ChatMessage> OneAnswerPerApproval(IList<ChatMessage> history)
    {
        var open = new Dictionary<string, Approval>(StringComparer.Ordinal);
        var all = new List<Approval>();
        for (var i = 0; i < history.Count; i++)
        {
            if (history[i].Role == ChatRole.Assistant)
            {
                foreach (var approval in all)
                {
                    approval.Closed |= approval.PassedOver || approval.Answers.Count > 0;
                }
            }

            for (var j = 0; j < history[i].Contents.Count; j++)
            {
                if (history[i].Contents[j] is ToolApprovalRequestContent request)
                {
                    // Servers that repeat the identifiers of calls repeat these too: a new request starts over.
                    all.Add(open[request.RequestId] = new Approval(request, i));
                }
                else if (history[i].Contents[j] is ToolApprovalResponseContent response)
                {
                    if (!open.TryGetValue(response.RequestId, out var asked))
                    {
                        // The application sent only the answers, or the request is no longer in a shortened history.
                        all.Add(open[response.RequestId] = asked = new Approval(null, i));
                    }

                    (asked.Closed ? asked.Late : asked.Answers).Add((i, j, response.Approved));
                }
            }

            if (ChatTurns.IsUserTurn(history[i]))
            {
                foreach (var approval in all)
                {
                    approval.PassedOver |= approval.Message < i;
                }
            }
        }

        var changed = all.Where(static a => a.Answers.Count > 1 || a.Late.Count > 0 || (a.Answers.Count == 0 && a.PassedOver)).ToList();
        if (changed.Count == 0)
        {
            return history;
        }

        var lateMessages = changed.SelectMany(a => a.Late).Select(answer => answer.Message).ToHashSet();
        var dropped = new HashSet<(int Message, int Content)>();   // places, because the same object may be there twice
        foreach (var approval in changed)
        {
            var kept = Math.Max(approval.Answers.FindIndex(static a => !a.Approved), 0);
            dropped.UnionWith(approval.Answers.Where((_, index) => index != kept).Concat(approval.Late).Select(static a => (a.Message, a.Content)));
        }

        var result = new List<ChatMessage>(history.Count + 1);
        for (var i = 0; i < history.Count; i++)
        {
            var message = history[i];
            if (dropped.Any(place => place.Message == i))
            {
                message = message.Clone();
                message.Contents = [.. history[i].Contents.Where((_, j) => !dropped.Contains((i, j)))];
            }

            if (message.Contents.Count > 0 || history[i].Contents.Count == 0)
            {
                result.Add(message);
            }
            // A rejection can supersede an approval before the model sees either answer.
            else if (lateMessages.Contains(i) && result.Count > 0 && result[^1].Role == ChatRole.Assistant)
            {
                result.Add(new ChatMessage(ChatRole.User, ClosedRequestNotice) { AdditionalProperties = new() { [Assistant.TurnContext.GeneratedKey] = true } });
            }

            AIContent[] rejections = [.. changed.Where(a => a.Message == i && a.Answers.Count == 0 && a.Request is not null).Select(static a => a.Request!.CreateResponse(false, PassedOverReason))];
            if (rejections.Length > 0)
            {
                result.Add(new ChatMessage(ChatRole.User, rejections));
            }
        }

        return result;
    }

    private static string PassedOverReason => ZiarnoTexts.Polish
        ? "Użytkownik nie zatwierdził tego wywołania i napisał nową wiadomość."
        : "The user did not approve this call and wrote a new message instead.";

    internal static string ClosedRequestNotice => ZiarnoTexts.Polish
        ? "Użytkownik odpowiedział na prośbę o zgodę, która jest już zamknięta. Ta odpowiedź niczego nie wykonała ani nie cofnęła."
        : "The user answered a request for approval that was already closed. This answer neither ran nor reversed an operation.";

    private sealed class Approval(ToolApprovalRequestContent? request, int message)
    {
        public ToolApprovalRequestContent? Request { get; } = request;

        public int Message { get; } = message;

        public List<(int Message, int Content, bool Approved)> Answers { get; } = [];

        /// <summary>Answers received after the model learned of an earlier answer or a skipped request.</summary>
        public List<(int Message, int Content, bool Approved)> Late { get; } = [];

        public bool PassedOver { get; set; }

        public bool Closed { get; set; }
    }

    /// <summary>
    /// Approvals (<c>Suggest</c>): the MEAI loop runs approved calls at the start of the turn, before the first model round.
    /// The call limit is assigned to them here, in history order. In the no-second-chance mode all of them are checked up front
    /// (unknown tool, arguments), so that the first one does not run before the second one fails. The round in the exception is 0.
    /// </summary>
    private void CheckApprovals(ToolTurnState state, IList<ChatMessage> history, ChatOptions? options)
    {
        if (!state.Settings.Strict && state.Settings.MaxCalls is null)
        {
            return;
        }

        var availableTools = state.OnDemand is { } onDemand
            ? onDemand.OfferedToolsCore(history, options?.ToolMode, state.ExtraNonFunctionTools)
            : options?.Tools;
        var contents = history.SelectMany(m => m.Contents).ToList();
        var done = contents.OfType<FunctionResultContent>().Select(r => r.CallId).ToHashSet(StringComparer.Ordinal);
        var count = 0;
        foreach (var approval in contents.OfType<ToolApprovalResponseContent>())
        {
            if (!approval.Approved || approval.ToolCall is not FunctionCallContent call || done.Contains(call.CallId))
            {
                continue;
            }

            count++;
            if (state.Settings.MaxCalls is { } max && count > max)
            {
                state.MarkOverLimit(call);
            }

            if (!state.Settings.Strict)
            {
                continue;
            }

            var function = ToolRoundChatClient.Find(availableTools, call.Name);
            ToolCallFailure? failure =
                function is null ? ToolCallFailure.Unknown
                : !state.ArgumentsValid(function, call) ? ToolCallFailure.InvalidArguments
                : null;
            if (failure is { } reason)
            {
                LogStrictFailure(_logger, state.Settings.Task, reason, call.Name, 0);
                throw new ToolCallException(state.Settings.Task, call.Name, reason, 0);
            }
        }
    }

    /// <summary>
    /// Right before a tool runs: the turn's call counter, the limit and, in the no-second-chance mode, the argument check
    /// (calls approved in <c>Suggest</c> mode did not go through the round layer) and a tool exception recorded as the turn's
    /// failure. The MEAI loop catches execution exceptions and returns them to the model, so the failure goes through the turn state and
    /// <see cref="FunctionInvocationContext.Terminate"/> (the loop ends without another model round).
    /// </summary>
    protected override ValueTask<object?> InvokeFunctionAsync(FunctionInvocationContext context, CancellationToken cancellationToken) =>
        InvokeToolAsync(context, cancellationToken);

    /// <summary>A failure flag keeps the provider history consistent after the original exception is lost in serialization.</summary>
    protected override IList<ChatMessage> CreateResponseMessages(ReadOnlySpan<FunctionInvocationResult> results)
    {
        var messages = base.CreateResponseMessages(results);
        foreach (var result in messages.SelectMany(static m => m.Contents).OfType<FunctionResultContent>())
        {
            if (result.Exception is not null)
            {
                (result.AdditionalProperties ??= [])[ZiarnoKeys.ToolFailed] = true;
            }
        }

        return messages;
    }

    internal async ValueTask<object?> InvokeToolAsync(FunctionInvocationContext context, CancellationToken cancellationToken)
    {
        // In a stream the loop looks for tools that need approval already before the next round starts.
        (context.Function as ToolRoundChatClient.RefusedFunction)?.Called();
        var state = ToolTurnState.From(context.Options);
        if (Extraction.UntrustedStructuredRead.IsActive)
        {
            context.Terminate = true;
            var refusal = Extraction.UntrustedStructuredRead.Refused("Reading untrusted content does not execute tools.");
            state?.Fail(refusal);
            return refusal.Message;
        }

        // MEAI goes on with the other calls of a round after a cancellation.
        cancellationToken.ThrowIfCancellationRequested();

        // The loop gives the function the same dictionary that is in the call of the history: an argument added by a wrapper of the application
        // would go into the next request as an argument of the model.
        context.Arguments = new AIFunctionArguments(new Dictionary<string, object?>(context.Arguments))
        {
            Context = context.Arguments.Context,
            Services = context.Arguments.Services,
        };
        if (state is null)
        {
            return ToolArguments.Refusal(context.Function, context.CallContent, IncludeDetailedErrors)
                ?? await InvokeWithSwitchAsync(context, null, cancellationToken).ConfigureAwait(false);
        }

        if (state.Failed)
        {
            // An earlier call in the same round failed (the MEAI loop checks Terminate only after the whole round), so the rest
            // does not run.
            context.Terminate = true;
            return null;
        }

        var name = context.Function.Name;
        var unloaded = state.OnDemand is not null
            && (OnDemandToolSession.IsUnloadedToolGuard(context.Function) || !state.IsOfferedInCurrentRound(name));

        // Marked whatever the reason of the refusal, so that the call's trace in the history does not unlock the tool in a later round or turn.
        object Refused(string notice) => !unloaded ? notice : new FunctionResultContent(context.CallContent.CallId, notice)
        {
            AdditionalProperties = new() { [OnDemandToolSession.UnloadedToolRefusalKey] = true },
        };

        if (state.FinalRound || state.IsOverLimit(context.CallContent))
        {
            // Over the limit (assigned in the order of the model response) or in a round with tool_choice: none: not executed, also
            // in the no-second-chance mode. A limit is a turn boundary, not a model error (Gemini returns several calls despite
            // AllowMultipleToolCalls = false; measured: 5 calls in a round with a limit of 3).
            if (state.FinalRound && state.FinalRounds >= 2)
            {
                // The model ignored tool_choice: none for the second time: end the turn instead of further rounds up to MaxToolRounds.
                context.Terminate = true;
            }

            LogLimitNotice(_logger, state.Settings.Task, name, state.Executed);
            return Refused(LimitNotice);
        }

        if (state.RequiredInstead(context.CallContent) is { } required)
        {
            LogRequiredFunctionNotice(_logger, state.Settings.Task, name, required);
            return Refused(RequiredFunctionNotice(required));
        }

        if (unloaded)
        {
            // In ToolErrors: Model mode a tool from a group that is not loaded does not run until the model opens the group.
            LogUnloadedToolNotice(_logger, state.Settings.Task, name, state.OnDemand!.DiscoveryToolName);
            return Refused(OnDemandToolSession.FormatUnloadedToolRefusal(name, state.OnDemand.DiscoveryToolName));
        }

        if (state.Settings.Strict && !state.ArgumentsValid(context.Function, context.CallContent))
        {
            return Terminate(context, state, new ToolCallException(state.Settings.Task, name, ToolCallFailure.InvalidArguments, state.Round + 1));
        }

        if (ToolArguments.IsUnreadable(context.CallContent) || ToolArguments.LacksArguments(context.Function, context.CallContent))
        {
            // Unreadable arguments: MEAI does not check FunctionCallContent.Exception and would run the tool with empty
            // arguments (confirmed by a test with an optional argument). Not executed and not counted; the model gets an error.
            LogInvalidArguments(_logger, state.Settings.Task, name);
            return InvalidArgumentsNotice;
        }

        if (ToolArguments.SchemaRefusal(context.Function, context.CallContent, IncludeDetailedErrors) is { } schemaRefusal)
        {
            LogSchemaRefusal(_logger, state.Settings.Task, name);
            return schemaRefusal;
        }

        // Check arguments before consuming a required call or acquiring a permit. An exception raised by the callback
        // may follow a write. Let the journal handle calls it can replay.
        var checkBinding = (name == state.PendingRequiredFunction || AiSwitchScope.Current is not null)
            && context.Function.GetService(typeof(Execution.JournaledAIFunction)) is null;
        if ((context.Function is ToolRoundChatClient.RefusedFunction || checkBinding)
            && ToolArguments.BinderRefusal(context.Function, context.CallContent) is { } binderRefusal)
        {
            LogSchemaRefusal(_logger, state.Settings.Task, name);
            return binderRefusal;
        }

        if (checkBinding && ToolArgumentValues.HasUnreadableNumber(context.Function, context.CallContent.Arguments))
        {
            LogSchemaRefusal(_logger, state.Settings.Task, name);
            return UnreadableValueNotice;
        }

        if (ToolRoundChatClient.NeedsApproval(context.Function) && !state.Approved.Contains((context.CallContent.CallId, name)))
        {
            // The loop asks before it runs such a call. If it ever misses one, nothing may run without an approval.
            LogNotApproved(_logger, state.Settings.Task, name);
            return NotExecutedNotice;
        }

        if (name == state.PendingRequiredFunction)
        {
            state.PendingRequiredFunction = null;   // unreadable arguments have not satisfied the requirement
        }

        state.CountExecution();
        try
        {
            using var invocation = state.AttachInvocation(context.Arguments);

            // The explicit classification of a generated tool applies outside a Toolbox too; the Toolbox wrapper counts only after its own guard.
            var writes = state.Settings.MaxWriteCalls is not null
                && context.Function.GetService(typeof(IToolWriteLimitBoundary)) is null
                && context.Function.GetService(typeof(GeneratedAIFunction)) is GeneratedAIFunction { Writes: true };
            if (writes && !state.TryCountWrite())
            {
                LogWriteLimitNotice(_logger, state.Settings.Task, name, state.WriteAttempts);
                return WriteLimitNotice;
            }

            using var covered = writes ? state.CoverInnerWrite(context.Function, wrapped: null, counted: true) : null;
            return await InvokeWithSwitchAsync(context, state, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (state.Settings.Strict && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            return Terminate(context, state, new ToolCallException(
                state.Settings.Task, name, ToolCallFailure.ToolException, state.Round + 1, ex.GetType().Name));
        }
    }

    private async ValueTask<object?> InvokeWithSwitchAsync(FunctionInvocationContext context, ToolTurnState? state, CancellationToken ct)
    {
        if (_services?.GetService<IAiSwitchGate>() is not { } gate)
            return await base.InvokeFunctionAsync(context, ct).ConfigureAwait(false);

        if (AiSwitchScope.Current is not { } scope || await gate.TryEnterAsync(scope, ct).ConfigureAwait(false) is not { } permit)
        {
            context.Terminate = true;
            var refusal = AiSwitchScope.Refused();
            state?.Fail(refusal);
            return refusal.Message;
        }

        if (ct.IsCancellationRequested)
        {
            await permit.DisposeAsync().ConfigureAwait(false);   // the tool did not start, so there is no effect to reconcile
            ct.ThrowIfCancellationRequested();
        }

        object? result;
        try
        {
            result = await base.InvokeFunctionAsync(context, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (Execution.ToolStart.NeverRan(error, context.Function))
        {
            await CloseAsync().ConfigureAwait(false);
            throw;
        }

        // A callback interrupted after sending may still have effects to reconcile.
        await CloseAsync().ConfigureAwait(false);
        return result;

        async ValueTask CloseAsync()
        {
            try { await permit.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                _logger.LogWarning(LoggedException.From(error), "The AI switch permit for tool {Tool} was not closed.", context.Function.Name);
            }
        }
    }

    private object? Terminate(FunctionInvocationContext context, ToolTurnState state, ToolCallException failure)
    {
        LogStrictFailure(_logger, failure.Task, failure.Reason, failure.ToolName, failure.Round);
        state.Fail(failure);
        context.Terminate = true;
        return null;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Task}: call of {Tool} is over the turn's tool limit ({Executed} executed); not executed, the model gets a limit notice")]
    private static partial void LogLimitNotice(ILogger logger, string task, string tool, int executed);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Task}: the call of {Tool} needs an approval and nobody approved it; not executed")]
    private static partial void LogNotApproved(ILogger logger, string task, string tool);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Task}: the model called {Tool} although the request requires {Required}; not executed, the model is told to call the required function")]
    private static partial void LogRequiredFunctionNotice(ILogger logger, string task, string tool, string required);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Task}: call of {Tool} has unreadable arguments; not executed, the model gets an argument error")]
    private static partial void LogInvalidArguments(ILogger logger, string task, string tool);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Task}: call of {Tool} has arguments outside the tool's schema; not executed, the model gets an argument error")]
    private static partial void LogSchemaRefusal(ILogger logger, string task, string tool);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Task}: call of tool {Tool}, which is not loaded; not executed, the model is told to use {DiscoveryTool}")]
    private static partial void LogUnloadedToolNotice(ILogger logger, string task, string tool, string discoveryTool);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Task}: call of {Tool} is over the turn's write limit ({Attempts} attempts); not executed, reads remain available")]
    internal static partial void LogWriteLimitNotice(ILogger logger, string task, string tool, int attempts);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Task}: {Reason}, tool {Tool}, round {Round}; the turn was aborted (ToolErrors: Fail)")]
    internal static partial void LogStrictFailure(ILogger logger, string task, ToolCallFailure reason, string? tool, int round);
}

/// <summary>
/// Layer of a single round under the tool loop. Before the round it takes the turn state out of the options and, when the round or call limit is
/// reached, sends the round with <c>tool_choice: none</c> and with the tool definitions (restores them if the MEAI loop removed them).
/// After the round, before the loop runs any call, it assigns the call limit in the order of the model response (excess calls
/// and calls in a round without tools do not run) and, in the no-second-chance mode, checks unknown tools, arguments
/// and, with <see cref="TaskOptions.FailOnParallelToolCalls"/>, several calls under <c>AllowMultipleToolCalls = false</c>.
/// The MEAI loop runs tools only after the round's stream ends, so in a stream the failures are thrown there too.
/// A response cut off by the output limit ends the turn with <see cref="LlmErrorKind.OutputTruncated"/> before any of its calls runs.
/// </summary>
internal sealed partial class ToolRoundChatClient(IChatClient innerClient, ILogger logger) : DelegatingChatClient(innerClient)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        messages = AnswerWithheld(messages);
        if (ToolTurnState.From(options) is not { } state)
        {
            return await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        }

        var list = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        var suppressPreselection = state.OnDemand is not null || OnDemandToolSession.ShouldSuppressPreselection(options);
        var (round, prepared) = Prepare(state, list, options!);
        var asked = prepared.Clone();   // a client below may change the options it gets
        ChatResponse response;
        using (suppressPreselection ? OnDemandToolSession.SuppressPreselection() : null)
        {
            response = await base.GetResponseAsync(FinalRoundMessages(state, list), prepared, cancellationToken).ConfigureAwait(false);
        }

        if (response.FinishReason == ChatFinishReason.Length && HasCalls(response.Messages.SelectMany(m => m.Contents)))
        {
            throw Truncated(response.ModelId, response.Usage);
        }

        var index = 0;
        foreach (var call in response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>())
        {
            if (Check(state, call, round, ref index, asked) is { } failure)
            {
                throw Strict(failure);
            }
        }

        if (WithholdReason(state, response.Messages.SelectMany(m => m.Contents), response.FinishReason == ChatFinishReason.ContentFilter, options!) is { } reason)
        {
            Withhold(state, response.Messages.SelectMany(m => m.Contents), round, reason);
        }
        else
        {
            KeepRefusedCallsFromApproval(state, response.Messages.SelectMany(m => m.Contents), options!);
        }

        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        messages = AnswerWithheld(messages);
        if (ToolTurnState.From(options) is not { } state)
        {
            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
            {
                yield return update;
            }

            yield break;
        }

        var list = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        var suppressPreselection = state.OnDemand is not null || OnDemandToolSession.ShouldSuppressPreselection(options);
        var (round, prepared) = Prepare(state, list, options!);
        var asked = prepared.Clone();   // a client below may change the options it gets
        var index = 0;

        // Refusal, content filter and output limit: the finish reason arrives after the calls, and the MEAI loop remembers calls to execute
        // the moment it gets them, so updates from the first call on wait until the end of the round's stream (execution starts
        // only after it anyway). The same for the application's own loop: it must not run a call from a response that is then cut off.
        // Text before a call flows immediately.
        List<ChatResponseUpdate>? held = null;
        var refused = false;
        var truncated = false;
        var called = false;
        ToolCallException? failure = null;
        UsageDetails? usage = null;
        string? modelId = null;
        using (suppressPreselection ? OnDemandToolSession.SuppressPreselection() : null)
        {
            await foreach (var update in base.GetStreamingResponseAsync(FinalRoundMessages(state, list), prepared, cancellationToken).ConfigureAwait(false))
            {
                foreach (var call in update.Contents.OfType<FunctionCallContent>())
                {
                    failure ??= Check(state, call, round, ref index, asked);
                }

                foreach (var reported in update.Contents.OfType<UsageContent>())
                {
                    (usage ??= new()).Add(reported.Details);
                }

                modelId ??= update.ModelId;
                called |= HasCalls(update.Contents);
                refused |= update.FinishReason == ChatFinishReason.ContentFilter;
                truncated |= update.FinishReason == ChatFinishReason.Length;
                if (held is null && called)
                {
                    held = [];
                }

                if (held is not null)
                {
                    held.Add(update);
                    continue;
                }

                yield return update;
            }
        }

        if (truncated && called)
        {
            throw Truncated(modelId, usage);
        }

        if (failure is not null)
        {
            throw Strict(failure);
        }

        if (held is null)
        {
            yield break;
        }

        if (WithholdReason(state, held.SelectMany(u => u.Contents), refused, options!) is { } reason)
        {
            Withhold(state, held.SelectMany(u => u.Contents), round, reason);
        }
        else
        {
            KeepRefusedCallsFromApproval(state, held.SelectMany(u => u.Contents), options!);
        }

        foreach (var update in held)
        {
            yield return update;
        }
    }

    private static bool HasCalls(IEnumerable<AIContent> contents) => contents.Any(c => c is FunctionCallContent { InformationalOnly: false });

    /// <summary>The arguments of the last call may be incomplete even when they parse. The usage was already recorded below this layer; the exception only carries it.</summary>
    private static LlmException Truncated(string? model, UsageDetails? usage) => BilledUsage.Attach(
        new LlmException(LlmErrorKind.OutputTruncated, "The output token limit cut off a response with tool calls; no tool was executed.", model: model), usage);

    private ToolCallException Strict(ToolCallException failure)
    {
        ToolLoopChatClient.LogStrictFailure(logger, failure.Task, failure.Reason, failure.ToolName, failure.Round);
        return failure;
    }

    /// <summary>
    /// Why the turn ends with the calls of this round not executed; null when the loop handles them. In a final round the loop answers calls of
    /// ordinary tools with <see cref="ToolLoopChatClient.LimitNotice"/>. A call of a tool that needs approval would become an approval
    /// request, and a call of an unknown tool never reaches the loop, so with those the round layer ends the turn.
    /// </summary>
    private static string? WithholdReason(ToolTurnState state, IEnumerable<AIContent> contents, bool refused, ChatOptions options)
    {
        if (refused && state.ExecutesTools)
        {
            return "the response ended with a refusal or a content filter";
        }

        if (state.CallsForbidden)
        {
            return "the request forbids tool calls";
        }

        if (state.ExecutesTools && state.Round >= state.LastLoopRound)
        {
            return "the model called tools again after the round limit";
        }

        if (!state.FinalRound)
        {
            return null;
        }

        var called = contents.OfType<FunctionCallContent>().Where(c => !c.InformationalOnly)
            .Select(c => Find(options.Tools ?? state.Tools, c.Name)).ToList();
        return called.Any(NeedsApproval) ? "the tool limit is reached and a tool needs approval"
            : state.FinalRounds >= 2 && called.All(t => t is null) ? "the model called unknown tools again after the tool limit"
            : null;
    }

    /// <summary>
    /// Calls that must not run, for example from a response that ended with a refusal or a content filter
    /// (<see cref="ChatFinishReason.ContentFilter"/>: Anthropic <c>refusal</c>, Responses <c>content_filter</c>, Gemini <c>SAFETY</c>…): they stay
    /// in the response, but with <see cref="FunctionCallContent.InformationalOnly"/> = true. The MEAI loop does not run them, does not ask for
    /// approval and does not start another round, so the response returns to the caller with the calls that were not executed.
    /// </summary>
    private void Withhold(ToolTurnState state, IEnumerable<AIContent> contents, int round, string reason)
    {
        var withheld = 0;
        foreach (var call in contents.OfType<FunctionCallContent>())
        {
            MarkUnloaded(state, call);
            if (!call.InformationalOnly)
            {
                call.InformationalOnly = true;
                withheld++;
            }
        }

        if (withheld > 0)
        {
            LogWithheld(logger, state.Settings.Task, withheld, round + 1, reason);
        }
    }

    /// <summary>A call without a result has to say by itself that its trace in the history does not unlock the tool.</summary>
    private static void MarkUnloaded(ToolTurnState state, FunctionCallContent call)
    {
        if (state.IsUnloaded(call.Name))
        {
            (call.AdditionalProperties ??= [])[OnDemandToolSession.UnloadedToolRefusalKey] = true;
        }
    }

    /// <summary>
    /// The MEAI loop asks for approval before it checks a call, and an approved call runs in a new turn that no longer knows why it was refused. When an
    /// allowed call of the round needs approval, the loop turns every call into a request, so the refused ones are withheld. Otherwise the loop
    /// gets their tools without the approval, and <see cref="ToolLoopChatClient.InvokeToolAsync"/> gives the model the reason.
    /// </summary>
    private static void KeepRefusedCallsFromApproval(ToolTurnState state, IEnumerable<AIContent> contents, ChatOptions options)
    {
        var calls = contents.OfType<FunctionCallContent>().Where(c => !c.InformationalOnly).Select(c => (Call: c, Tool: Find(options.Tools, c.Name))).ToList();
        if (!state.ExecutesTools || !calls.Any(c => NeedsApproval(c.Tool)))
        {
            return;
        }

        var refused = calls.Where(c => state.IsOverLimit(c.Call) || state.RequiredInstead(c.Call) is not null || state.IsUnloaded(c.Call.Name) || (c.Tool is null
            ? ToolArguments.IsUnreadable(c.Call) || ToolArguments.LacksArguments(null, c.Call)
            : ToolArguments.ApprovalRefusal(c.Tool, c.Call) is not null)).ToList();
        if (calls.Except(refused).Any(c => NeedsApproval(c.Tool)))
        {
            foreach (var (call, _) in refused)
            {
                MarkUnloaded(state, call);
                call.InformationalOnly = true;
            }
        }
        else
        {
            options.Tools = [.. options.Tools!.Select(t => t is AIFunction function && NeedsApproval(t) && refused.Any(c => c.Tool == t) ? new RefusedFunction(function) : t)];
        }
    }

    internal static bool NeedsApproval(AITool? tool) => tool?.GetService(typeof(ApprovalRequiredAIFunction)) is not null;

    /// <summary>Stands in the loop for a tool that needs approval and whose calls are all refused in this round. It hides the approval only until the loop hands over the first call.</summary>
    internal sealed class RefusedFunction(AIFunction function) : DelegatingAIFunction(function)
    {
        private volatile bool _called;

        public AIFunction Tool => InnerFunction;

        public void Called() => _called = true;

        public override object? GetService(Type serviceType, object? serviceKey = null) =>
            !_called && serviceType == typeof(ApprovalRequiredAIFunction) ? null : base.GetService(serviceType, serviceKey);

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The call was refused in this round.");
    }

    /// <summary>
    /// Note at the end of the history in the final round (only in the request, not in the turn history). <c>tool_choice: none</c> alone is not enough:
    /// Gemini 3.6 and 3.8 Flash on Vertex called a tool from the history despite NONE mode (and even without function declarations), and Claude
    /// Haiku 5.5 ended the turn mid-sentence (measured in November 2026). It goes at the end and not in the instructions, so the start of the request
    /// (instructions, tools, history) stays the same and the prompt cache works.
    /// </summary>
    internal static string FinalRoundNote =>
        (ZiarnoTexts.Polish
            ? "Limit narzędzi w tej turze został wyczerpany — nie wywołuj już narzędzi. Odpowiedz teraz użytkownikowi na podstawie dotychczasowych wyników."
            : "The tool limit for this turn has been reached. Do not call any more tools. Answer the user now based on the results you already have.");

    /// <summary>Marker of the final round note, so that tool preselection does not count it as a new turn (<see cref="ChatTurns"/>).</summary>
    internal const string FinalRoundNoteKey = "ziarno.final_round_note";

    private static IEnumerable<ChatMessage> FinalRoundMessages(ToolTurnState state, IEnumerable<ChatMessage> messages) =>
        state.FinalRound
            ? [.. messages, new ChatMessage(ChatRole.User, state.Settings.FinalRoundNote ?? FinalRoundNote) { AdditionalProperties = new() { [FinalRoundNoteKey] = true } }]
            : messages;

    /// <summary>
    /// A withheld call (<see cref="Withhold"/>, a refusal in a provider's parser) ends its turn without a result, and providers refuse a
    /// conversation that goes on after a call without one. Here it gets <see cref="ToolLoopChatClient.NotExecutedNotice"/>, only in the request.
    /// </summary>
    internal static IEnumerable<ChatMessage> AnswerWithheld(IEnumerable<ChatMessage> messages)
    {
        var history = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        if (!history.Any(m => m.Contents.Any(c => c is FunctionCallContent { InformationalOnly: true })))
        {
            return history;
        }

        var results = ToolCallResults.Match(history);
        var complete = new List<ChatMessage>(history.Count + 1);
        foreach (var message in history)
        {
            complete.Add(message);
            AIContent[] notices = [.. message.Contents.OfType<FunctionCallContent>().Where(c => c.InformationalOnly && !results.ContainsKey(c))
                .Select(c => new FunctionResultContent(c.CallId, ToolLoopChatClient.NotExecutedNotice))];
            if (notices.Length > 0)
            {
                complete.Add(new ChatMessage(ChatRole.Tool, notices));
            }
        }

        return complete;
    }

    private (int Round, ChatOptions Options) Prepare(ToolTurnState state, IReadOnlyList<ChatMessage> messages, ChatOptions options)
    {
        var round = state.NextRound();
        state.ClearMarks();
        state.CallsForbidden = options.ToolMode is NoneChatToolMode;
        if (options.Tools?.Any(t => t is RefusedFunction) == true)
        {
            options.Tools = [.. options.Tools.Select(t => t is RefusedFunction refused ? refused.Tool : t)];
        }

        var prepared = options.Clone();
        prepared.AdditionalProperties!.Remove(ToolTurnState.Key);
        prepared.AdditionalProperties.Remove(OnDemandToolSession.OptionKey); // the on-demand session is already in the state
        prepared.AdditionalProperties.Remove(OnDemandToolSession.SuppressPreselectionOptionKey); // selector suppression marker, not for the provider
        prepared.AdditionalProperties.Remove(ZiarnoKeys.MaxToolRounds);      // the turn limit is already in the state, not for the provider
        prepared.AdditionalProperties.Remove(ZiarnoKeys.FinalRoundNote);     // the final round note is already in the state
        if (prepared.AdditionalProperties.Count == 0)
        {
            prepared.AdditionalProperties = null;
        }

        // The MEAI loop drops the required function after the first round. When the model called another one then, nothing ran and the requirement stays.
        if (round == 0)
        {
            state.PendingRequiredFunction = (options.ToolMode as RequiredChatToolMode)?.RequiredFunctionName;
        }
        else if (state.PendingRequiredFunction is { } pending && prepared.ToolMode is null)
        {
            prepared.ToolMode = ChatToolMode.RequireSpecific(pending);
        }

        if (state.OnDemand is { } onDemand)
        {
            var offered = onDemand.OfferedToolsCore(messages, prepared.ToolMode, state.ExtraNonFunctionTools);
            prepared.Tools = offered;
            // Synchronize the tool list on the MEAI loop options (already cloned in ToolTurnState.Attach):
            // newly loaded groups become executable (including ApprovalRequiredAIFunction), and groups that are not loaded stay behind the guard.
            options.Tools = state.BuildLoopTools(offered);
            state.SetOfferedTools(offered);
        }

        var settings = state.Settings;
        var limitReached = round >= settings.MaxRounds || (settings.MaxCalls is { } max && state.Executed >= max);
        state.FinalRound = limitReached && (ToolTurnState.HasFunctions(prepared.Tools) || ToolTurnState.HasFunctions(state.Tools));
        if (state.FinalRound)
        {
            // The definitions stay (prompt cache; Anthropic rejects a history with tool_use without tool definitions); the model will not use them.
            if (state.OnDemand is null && !ToolTurnState.HasFunctions(prepared.Tools))
            {
                prepared.Tools = state.Tools;
            }

            prepared.ToolMode = ChatToolMode.None;
            state.CountFinalRound();
            LogFinalRound(logger, settings.Task, round + 1, state.Executed);
        }

        return (round, prepared);
    }

    /// <summary>Counts the call against the limits; returns the failure that ends the turn in the no-second-chance mode.</summary>
    private static ToolCallException? Check(ToolTurnState state, FunctionCallContent call, int round, ref int index, ChatOptions prepared)
    {
        if (call.InformationalOnly)
        {
            return null;   // call handled on the provider side; the loop does not run it
        }

        index++;
        var settings = state.Settings;
        if (state.CallsForbidden)
        {
            return settings.Strict ? new ToolCallException(settings.Task, call.Name, ToolCallFailure.Unknown, round + 1) : null;
        }

        var required = (prepared.ToolMode as RequiredChatToolMode)?.RequiredFunctionName;
        var notRequired = required is not null && call.Name != required;
        if (settings.Strict)
        {
            AIFunctionDeclaration? function = null;
            ToolCallFailure? failure =
                settings.FailOnParallel && prepared.AllowMultipleToolCalls == false && index > 1 ? ToolCallFailure.ParallelCalls
                : notRequired || (function = Find(prepared.Tools ?? state.Tools, call.Name)) is null ? ToolCallFailure.Unknown
                : !state.ArgumentsValid(function, call) ? ToolCallFailure.InvalidArguments
                : null;
            if (failure is { } reason)
            {
                return new ToolCallException(settings.Task, call.Name, reason, round + 1);
            }
        }

        if (notRequired)
        {
            state.MarkNotRequired(call, required!);
            index--;   // it will not run, so it does not use up the call limit
            return null;
        }

        // Limit: the first calls in response order, as many as remain up to MaxToolCalls; the rest, and calls in a round with
        // tool_choice: none, do not run (deterministic also with parallel execution).
        if (state.FinalRound || (settings.MaxCalls is { } max && index > max - state.Executed))
        {
            state.MarkOverLimit(call);
        }

        return null;
    }

    internal static AIFunctionDeclaration? Find(IList<AITool>? tools, string name) =>
        tools?.OfType<AIFunctionDeclaration>().FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal));

    [LoggerMessage(Level = LogLevel.Information, Message = "{Task}: round {Round} without tools (tool_choice: none); round or call limit reached ({Calls} calls)")]
    private static partial void LogFinalRound(ILogger logger, string task, int round, int calls);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Task}: {Count} tool calls in round {Round} were not executed, because {Reason}; the turn ends without another round")]
    private static partial void LogWithheld(ILogger logger, string task, int count, int round, string reason);
}

/// <summary>Finds the result of each call in a history. An identifier is unique only within one group of calls: some servers repeat it, others leave it empty.</summary>
internal static class ToolCallResults
{
    /// <summary>
    /// Results by call object; a call without a result is missing. A group ends at a message with neither calls nor results from anyone but the
    /// assistant, and where new calls follow a message of results. A provider may put its own calls and their results in one message.
    /// </summary>
    public static Dictionary<FunctionCallContent, FunctionResultContent> Match(IReadOnlyList<ChatMessage> history)
    {
        var matched = new Dictionary<FunctionCallContent, FunctionResultContent>(ReferenceEqualityComparer.Instance);
        var open = new List<FunctionCallContent>();
        var answers = false;
        foreach (var message in history)
        {
            var calls = message.Contents.Any(c => c is FunctionCallContent);
            var results = message.Contents.Any(c => c is FunctionResultContent);
            if (calls ? answers : !results && message.Role != ChatRole.Assistant)
            {
                open.Clear();
                answers = false;
            }

            answers |= results && !calls;
            foreach (var content in message.Contents)
            {
                if (content is FunctionCallContent call)
                {
                    open.Add(call);
                }
                else if (content is FunctionResultContent result && open.FindIndex(c => c.CallId == result.CallId) is >= 0 and var index)
                {
                    matched[open[index]] = result;
                    open.RemoveAt(index);
                }
            }
        }

        return matched;
    }
}

/// <summary>
/// Checks call arguments against the tool schema: <see cref="IsValid"/> in the no-second-chance mode and before drafts,
/// <see cref="Refusal"/> in the default mode, where the function's own binder rejects the rest. The basic contract of <see cref="IsValid"/> covers:
/// unreadable argument JSON, a missing required argument, an extra argument (when the schema does not allow additional ones), a wrong type, a text value
/// outside <c>enum</c>, a number that the binder of a method would turn into an undefined enum value or infinity (<see cref="ToolArgumentValues"/>).
/// A GeneratedAIFunction can additionally check its own readers, and in ReadJson values the required fields, nulls and the same numbers.
/// A journaled function postpones the preflight until the history is resolved atomically. Other functions get only the basic contract.
/// </summary>
internal static class ToolArguments
{
    public static bool IsValid(AIFunctionDeclaration function, FunctionCallContent call)
        => IsBasicValid(function, call) && (function.GetService(typeof(Execution.JournaledAIFunction)) is not null || GeneratedReadersAccept(function, call));

    internal static bool IsValidForCapture(AIFunctionDeclaration function, FunctionCallContent call)
        => IsBasicValid(function, call) && GeneratedReadersAccept(function, call);

    internal static bool GeneratedReadersAccept(AIFunctionDeclaration function, FunctionCallContent call)
    {
        if (function.GetService(typeof(GeneratedAIFunction)) is not GeneratedAIFunction generated) return true;
        return generated.PreflightArguments(BinderArguments(call)) != false;
    }

    private static AIFunctionArguments BinderArguments(FunctionCallContent call)
    {
        var arguments = call.Arguments as AIFunctionArguments ?? new AIFunctionArguments();
        if (call.Arguments is not null && !ReferenceEquals(arguments, call.Arguments))
            foreach (var pair in call.Arguments) arguments.Add(pair.Key, pair.Value);
        return arguments;
    }

    internal static bool HasWireError(FunctionCallContent call) => ZiarnoJson.HasUnreadableArguments(call);

    /// <summary>
    /// The provider sent blank argument text although the tool declares parameters, or is not known (null): the call does not say what the
    /// model wanted, and optional parameters would silently get their defaults.
    /// </summary>
    internal static bool LacksArguments(AIFunctionDeclaration? function, FunctionCallContent call) =>
        ZiarnoJson.HasBlankArguments(call)
        && (function is null || DeclaresParameters(function.JsonSchema, function.JsonSchema, []));

    /// <summary>Whether the schema names any parameter, also through a composition or a reference. A reference that leads elsewhere may name one.</summary>
    private static bool DeclaresParameters(JsonElement schema, JsonElement root, HashSet<string> followed) =>
        schema.ValueKind == JsonValueKind.Object && schema.EnumerateObject().Any(field => field.Name switch
        {
            "properties" or "patternProperties" => field.Value.ValueKind == JsonValueKind.Object && field.Value.EnumerateObject().Any(),
            "allOf" or "anyOf" or "oneOf" => field.Value.ValueKind == JsonValueKind.Array
                && field.Value.EnumerateArray().Any(part => DeclaresParameters(part, root, followed)),
            "if" or "then" or "else" => DeclaresParameters(field.Value, root, followed),
            "$ref" when field.Value.ValueKind == JsonValueKind.String && field.Value.GetString() is { } pointer =>
                followed.Add(pointer) && (Target(root, pointer) is not { } target || DeclaresParameters(target, root, followed)),
            "$dynamicRef" => true,
            _ => false,
        });

    private static JsonElement? Target(JsonElement root, string pointer)
    {
        if (pointer != "#" && !pointer.StartsWith("#/", StringComparison.Ordinal))
        {
            return null;
        }

        var current = root;
        foreach (var segment in pointer.Split('/').Skip(1).Select(s => s.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal)))
        {
            if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(segment, out var field))
            {
                current = field;
            }
            else if (current.ValueKind == JsonValueKind.Array && int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                && index < current.GetArrayLength())
            {
                current = current[index];
            }
            else
            {
                return null;
            }
        }

        return current;
    }

    internal static bool IsUnreadable(FunctionCallContent call) => HasWireError(call)
        || call.Arguments is { Count: > 0 } arguments && AiPseudonymizationSession.HasUnrestoredValue(ZiarnoJson.SerializeArguments(arguments));

    /// <summary>Text for the model when the call must not run in the default mode; null = the function may run.</summary>
    internal static string? Refusal(AIFunctionDeclaration function, FunctionCallContent call, bool detailedErrors) =>
        IsUnreadable(call) || LacksArguments(function, call) ? ToolLoopChatClient.InvalidArgumentsNotice : SchemaRefusal(function, call, detailedErrors);

    /// <summary>Text for the model when nobody should be asked to approve the call, because it must not or cannot run; null = ask.</summary>
    internal static string? ApprovalRefusal(AIFunctionDeclaration function, FunctionCallContent call) =>
        Refusal(function, call, detailedErrors: false) ?? BinderRefusal(function, call);

    /// <summary>
    /// What the function's own binder is certain to refuse. The journal of a journaled function may still replay a call whose values the readers
    /// refuse, so there only a missing argument counts.
    /// </summary>
    internal static string? BinderRefusal(AIFunctionDeclaration function, FunctionCallContent call) =>
        MissingRequired(function.JsonSchema, call.Arguments) is { } missing ? ToolLoopChatClient.MissingArgumentNotice(missing)
        : function.GetService(typeof(GeneratedAIFunction)) is GeneratedAIFunction generated
            && function.GetService(typeof(Execution.JournaledAIFunction)) is null
            && generated.RefusesArguments(BinderArguments(call)) ? ToolLoopChatClient.UnreadableValueNotice
        : null;

    private static string? MissingRequired(JsonElement schema, IDictionary<string, object?>? arguments) =>
        schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array
            ? required.EnumerateArray().Where(name => name.ValueKind == JsonValueKind.String).Select(name => name.GetString()!)
                .FirstOrDefault(name => arguments?.ContainsKey(name) != true)
            : null;

    /// <summary>
    /// Schema violations that a binder accepts without an error, so the tool would run with a value the model did not choose:
    /// an unknown argument name while a declared argument is missing (the missing one would silently get its default), and at any depth a number
    /// that is not a member of an enum or that is infinity in its floating-point type. Everything else is left to the binder, which is more lenient than the schema on purpose
    /// (numbers written as text, enum names in another case).
    /// </summary>
    internal static string? SchemaRefusal(AIFunctionDeclaration function, FunctionCallContent call, bool detailedErrors)
    {
        if (call.Arguments is not { Count: > 0 } arguments
            || function.JsonSchema is not { ValueKind: JsonValueKind.Object } schema
            || !schema.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (IgnoresUnknownArguments(function, schema)
            && arguments.Keys.Any(name => !properties.TryGetProperty(name, out _))
            && properties.EnumerateObject().Any(property => !arguments.ContainsKey(property.Name)))
        {
            var unknown = detailedErrors
                ? string.Join(", ", arguments.Keys.Where(name => !properties.TryGetProperty(name, out _)).Take(5)
                    .Select(name => Agents.AgentRunValidation.Truncate(name, 64)))
                : null;
            return ToolLoopChatClient.UnknownArgumentsNotice(string.Join(", ", properties.EnumerateObject().Select(property => property.Name)), unknown);
        }

        return ToolArgumentValues.Find(function, arguments) switch
        {
            { IsEnum: true } found => ToolLoopChatClient.UndefinedValueNotice(found.Path),
            { } found => ToolLoopChatClient.TooLargeNumberNotice(found.Path),
            null => null,
        };
    }

    /// <summary>
    /// The schema forbids other arguments, or says nothing and the function binds by name. A function with its own schema and
    /// invocation (for example a remote tool), or one that takes the whole argument set, may use a name that is not declared.
    /// </summary>
    private static bool IgnoresUnknownArguments(AIFunctionDeclaration function, JsonElement schema)
    {
        if (schema.TryGetProperty("additionalProperties", out var extra))
        {
            return extra.ValueKind == JsonValueKind.False;
        }

        return function.GetService(typeof(GeneratedAIFunction)) is not null
            || ((function as AIFunction)?.UnderlyingMethod is { } method
                && method.GetParameters().All(parameter => parameter.ParameterType != typeof(AIFunctionArguments)));
    }

    internal static bool IsBasicValid(AIFunctionDeclaration function, FunctionCallContent call)
    {
        if (HasWireError(call) || LacksArguments(function, call))
        {
            return false;   // the parser could not read the argument JSON, or there was none to read
        }

        var schema = function.JsonSchema;
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        var arguments = call.Arguments;
        if (MissingRequired(schema, arguments) is not null)
        {
            return false;
        }

        if (arguments is null || arguments.Count == 0)
        {
            return true;
        }

        // Schema without "properties" (a tool without parameters): every argument is extra.
        var hasProperties = schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object;
        var allowExtra = schema.TryGetProperty("additionalProperties", out var extra) && extra.ValueKind is JsonValueKind.True or JsonValueKind.Object;
        foreach (var (name, value) in arguments)
        {
            if (!hasProperties || !properties.TryGetProperty(name, out var property))
            {
                // Extra argument: allowed only when the schema explicitly permits additional ones (additionalProperties: true/object).
                if (!allowExtra)
                {
                    return false;
                }

                continue;
            }

            if (!Matches(property, value))
            {
                return false;
            }
        }

        return ToolArgumentValues.Find(function, arguments) is null;
    }

    private static bool Matches(JsonElement property, object? value)
    {
        if (property.ValueKind != JsonValueKind.Object || Kind(value) is not { } kind)
        {
            return true;   // schema without constraints, or a value of an unknown kind: not judged
        }

        if (property.TryGetProperty("type", out var type))
        {
            var allowed = type.ValueKind switch
            {
                JsonValueKind.String => [type.GetString()],
                JsonValueKind.Array => type.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()).ToArray(),
                _ => Array.Empty<string?>(),
            };
            if (allowed.Length > 0 && !allowed.Any(t => Fits(t, kind, value)))
            {
                return false;
            }
        }

        // enum: the value must be on the list (also an enum with null, for example for a Nullable type, and without a type field).
        if (property.TryGetProperty("enum", out var values) && values.ValueKind == JsonValueKind.Array)
        {
            return value switch
            {
                JsonElement element => values.EnumerateArray().Any(v => JsonElement.DeepEquals(v, element)),
                string text => values.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.String && string.Equals(v.GetString(), text, StringComparison.Ordinal)),
                null => values.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.Null),
                _ => true,
            };
        }

        return true;
    }

    private static bool Fits(string? type, JsonValueKind kind, object? value) => type switch
    {
        "string" => kind == JsonValueKind.String,
        "number" => kind == JsonValueKind.Number,
        "integer" => kind == JsonValueKind.Number && IsInteger(value),
        "boolean" => kind is JsonValueKind.True or JsonValueKind.False,
        "array" => kind == JsonValueKind.Array,
        "object" => kind == JsonValueKind.Object,
        "null" => kind == JsonValueKind.Null,
        _ => true,
    };

    private static bool IsInteger(object? value) => value switch
    {
        JsonElement element => element.TryGetInt64(out _) || (element.TryGetDecimal(out var d) && decimal.Truncate(d) == d),
        int or long or short or byte or sbyte or uint or ulong or ushort => true,
        double d => Math.Abs(d % 1) < double.Epsilon,
        float f => Math.Abs(f % 1) < float.Epsilon,
        decimal m => decimal.Truncate(m) == m,
        _ => true,
    };

    private static JsonValueKind? Kind(object? value) => value switch
    {
        null => JsonValueKind.Null,
        JsonElement element => element.ValueKind,
        string => JsonValueKind.String,
        bool flag => flag ? JsonValueKind.True : JsonValueKind.False,
        int or long or short or byte or sbyte or uint or ulong or ushort or double or float or decimal => JsonValueKind.Number,
        _ => null,
    };
}
