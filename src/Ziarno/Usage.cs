using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Ziarno.Audit;
using Ziarno.Batch;

namespace Ziarno;

/// <summary>Origin of the number of tokens or billing units in a record. Unknown keeps the meaning of older and unmarked paths.</summary>
public enum UsageTokenSource
{
    Unknown = 0,
    Provider = 1,
    Estimate = 2,
    Mixed = 3,
    /// <summary>
    /// Call billed at a fixed rate per unit other than tokens (for example a ranking query, characters of speech synthesis,
    /// duration of audio or video, or the number of images). Missing token counters follow from the provider's billing model, not from missing telemetry.
    /// </summary>
    UnitBilled = 4,
}

/// <summary>One model call: task, model, tokens, cost, duration. Each tool round is a separate record.</summary>
public sealed record LlmUsageRecord
{
    internal bool AuditContentFiltered { get; init; }
    internal string? AuditGuardrail { get; init; }
    internal string? AuditGuardrailPhase { get; init; }

    /// <summary>Application operation the call belongs to; null outside an <see cref="AiOperationScope"/>.</summary>
    public AiOperationContext? AiOperation { get; init; }

    public required string Task { get; init; }

    /// <summary>Tenant paying for the call (from <c>LlmBudget.For</c> or <c>ChatOptions.WithBudget</c>), for costs per tenant.</summary>
    public string? Tenant { get; init; }

    /// <summary>User paying for the call (same sources as the tenant).</summary>
    public string? User { get; init; }

    /// <summary>Role of the actor at the time of the call, as determined by the application.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Role { get; init; }

    /// <summary>Team of the actor at the time of the call, as determined by the application.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Team { get; init; }

    /// <summary>The single confirmed data class shared by all LiteLLM attempts in the record. Null when it cannot be assigned unambiguously.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DataClass { get; init; }

    /// <summary>Configured alias of the model that actually answered (after a failover, the fallback).</summary>
    public required string Model { get; init; }

    public required string Provider { get; init; }

    /// <summary>Model returned by the provider (for example <c>gpt-6.1-sol-2026-09-29</c>).</summary>
    public string? ProviderModelId { get; init; }

    /// <summary>
    /// <c>chat</c>, <c>embeddings</c>, <c>realtime</c> (a response in a voice session), <c>realtime-transcription</c> (transcription of the
    /// user's speech in a session, by a separate model), <c>batch</c> (a Batch API request, costed at the batch rate),
    /// <c>text-to-speech</c> and <c>speech-to-text</c> (speech synthesis and transcription), <c>image-generation</c> and <c>image-edit</c>
    /// (images), <c>compaction</c> (the summarizing call of conversation compaction: the summarizing task, with the payer of the
    /// conversation call) or <c>abandoned</c> (an interrupted or unused call that the provider usually still bills: a hedging loser,
    /// a cancellation, a timeout, a broken stream; the cost is the same as in the budget).
    /// </summary>
    public string Operation { get; init; } = "chat";

    public bool Streaming { get; init; }

    public long InputTokens { get; init; }

    /// <summary>
    /// Origin of the tokens or units used for costing. A successful OpenAI/Azure chat call may keep the known counters and estimate the missing
    /// ones (Mixed), derive them from the provider's total (Provider) or estimate both (Estimate).
    /// For OpenAI/Azure embeddings, incomplete usage means the whole input is estimated, at no less than what the provider confirmed in
    /// the complete batches. This does not change the nullable usage returned by MEAI.
    /// Vertex, Gemini API and Ollama embeddings are Provider when the provider returns a complete count and Estimate otherwise. An
    /// <c>abandoned</c> record of an interrupted chat call is Estimate, Mixed or Provider, depending on what the provider managed to report.
    /// A record of an error before any response (zero tokens) is Estimate. Decision model calls with <c>usage</c> in the response are Provider.
    /// Paths billed in non-token units (ranking queries, rerankers paid per request, moderation, and speech, images or video billed by
    /// characters, duration or item) set <see cref="UsageTokenSource.UnitBilled"/>; token-billed speech, image, video and realtime paths with
    /// reported tokens set <see cref="UsageTokenSource.Provider"/>. Missing telemetry on a token-billed model stays
    /// <see cref="UsageTokenSource.Unknown"/>.
    /// </summary>
    public UsageTokenSource TokenSource { get; init; }

    /// <summary>
    /// Number of observed HttpClient.SendAsync attempts issued by the library within this record, including failed and retried ones.
    /// Null: not fully observed; 0: confirmed that there were no attempts. Excludes OAuth, handler internals and calls made on the service side.
    /// It is neither the number of provider charges nor a limit reservation before the next attempt. Historical records and APIs that are not
    /// instrumented keep null.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? ModelTransportAttempts { get; init; }

    /// <summary>Identifiers, cost and HTTP signals observed on the configured LiteLLM route.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<LiteLlmCall>? LiteLlmCalls { get; init; }

    /// <summary>Part of <see cref="InputTokens"/> served from the prefix cache.</summary>
    public long CachedInputTokens { get; init; }

    /// <summary>Part of <see cref="InputTokens"/> written to the prompt cache (Anthropic; more expensive than regular input).</summary>
    public long CacheWriteInputTokens { get; init; }

    /// <summary>Output tokens, including reasoning tokens.</summary>
    public long OutputTokens { get; init; }

    public long ReasoningTokens { get; init; }

    /// <summary>Part of <see cref="InputTokens"/> that is audio (realtime, transcription).</summary>
    public long InputAudioTokens { get; init; }

    /// <summary>Part of <see cref="OutputTokens"/> that is audio (the model's voice).</summary>
    public long OutputAudioTokens { get; init; }

    /// <summary>Characters of text turned into speech (synthesis billed by characters, such as Azure Speech).</summary>
    public long Characters { get; init; }

    /// <summary>Audio duration in milliseconds: the synthesized recording or the audio passed to transcription.</summary>
    public long AudioDurationMs { get; init; }

    /// <summary>Number of images returned by the model (image generation and editing).</summary>
    public long Images { get; init; }

    /// <summary>Duration of the generated video in milliseconds.</summary>
    public long VideoDurationMs { get; init; }

    /// <summary>Number of video clips returned by the model.</summary>
    public long Videos { get; init; }

    /// <summary>
    /// Claude reasoning blocks dropped by the API because the beginning of the conversation has changed since they were created
    /// (<see cref="ZiarnoKeys.ThinkingDroppedBlocks"/>). A block is counted once per chat call, in the round where it was first
    /// dropped. Later tool rounds of the same turn with the same block report 0, so the sum over the records of a turn is the number of distinct
    /// dropped blocks. 0 for other providers and for the <c>Default</c> mode.
    /// </summary>
    public long ThinkingDroppedBlocks { get; init; }

    /// <summary>
    /// Retries of the <c>Recover</c> mode after a 400 error about mismatched reasoning blocks (<see cref="ZiarnoKeys.ThinkingRecoverRetries"/>):
    /// 1 when the response of this round came from a retry that dropped the blocks. The rejected request has no record of its own (the provider
    /// reports no usage for it); the <see cref="Cost"/> of the round is the cost of the retry.
    /// </summary>
    public long ThinkingRecoverRetries { get; init; }

    /// <summary>
    /// Requests of this round rejected by the Anthropic strict schema grammar and retried with a smaller strict set
    /// (<see cref="ZiarnoKeys.StrictGrammarRetries"/>). Rejections have no records of their own; <see cref="Cost"/> is the cost of the retry and
    /// <see cref="Duration"/> includes the rejections.
    /// </summary>
    public long StrictGrammarRetries { get; init; }

    /// <summary>
    /// Tools of this round sent without strict because the strict set was reduced after a grammar rejection
    /// (<see cref="ZiarnoKeys.StrictGrammarDemotedTools"/>), including rounds that took the reduced set from memory or from the conversation history.
    /// </summary>
    public long StrictGrammarDemotedTools { get; init; }

    public decimal? Cost { get; init; }

    public string? Currency { get; init; }

    public TimeSpan Duration { get; init; }

    public bool Success { get; init; } = true;

    public LlmErrorKind? Error { get; init; }

    public DateTimeOffset Timestamp { get; init; }

    /// <summary>
    /// Round number within the chat call (1, 2, …: successive model requests in one turn with tools). Records of one round share the number:
    /// the response of the winning model, and the <c>abandoned</c> record of a hedging loser or of a model that timed out before a
    /// failover. Null outside the chat pipeline (embeddings, decisions, reranking, voice, batches). Grouped view:
    /// <see cref="UsageScope.Rounds"/>.
    /// </summary>
    public int? Round { get; init; }

    /// <summary>Number of the chat call within the process; it separates the rounds of several calls in one scope (<see cref="UsageScope.Rounds"/>).</summary>
    internal long CallSequence { get; init; }

    /// <summary>Depth of the chat call (1: called by the application; more: nested, outside <see cref="UsageScope.Rounds"/> of the parent scope).</summary>
    internal int CallDepth { get; init; }

    internal LlmUsageRecord WithAttribution(Budgets.BudgetSubject? subject)
    {
        var actor = Role is null && Team is null && subject is not null && (Tenant, User) == (subject.Tenant, subject.User)
            ? AiAuditContext.For(Tenant, User, subject.Scope) : null;
        var dataClass = LiteLlmCalls is { Count: > 0 } calls ? CommonDataClass(calls) : DataClass;
        if (actor is null && dataClass == DataClass) return this;

        return this with
        {
            Role = actor?.Role ?? Role,
            Team = actor?.Team ?? Team,
            DataClass = dataClass,
        };
    }

    internal static string? CommonDataClass(IReadOnlyList<LiteLlmCall> calls)
    {
        if (calls.Count == 0) return null;
        var first = calls[0].DataClass;
        if (!AiAuditContext.IsLabel(first)) return null;
        for (var index = 1; index < calls.Count; index++)
            if (!string.Equals(first, calls[index].DataClass, StringComparison.Ordinal)) return null;
        return first;
    }
}

/// <summary>
/// One round of a chat call: the model that answered and all records of the round (including a hedging loser or a model abandoned after a
/// timeout). Intended for an application's own ledger that prices a turn with tools per round.
/// </summary>
/// <param name="Round">Round number (from 1).</param>
/// <param name="Records">Records of the round: the response (<c>chat</c>, also a failed one) and the <c>abandoned</c> records.</param>
public sealed record UsageRound(int Round, IReadOnlyList<LlmUsageRecord> Records)
{
    /// <summary>
    /// The successful response of the round (<c>chat</c>, <c>Success</c>). Null when the round did not finish (a stopped stream) or ended with
    /// an error (<see cref="Records"/> then contains the <c>chat</c> error record without a cost).
    /// </summary>
    public LlmUsageRecord? Answer => Records.FirstOrDefault(r => r.Operation == "chat" && r.Success);

    /// <summary>
    /// Alias of the model that answered in this round (with hedging and failover, the winner). Without a response: the model from the error
    /// record or the interrupted one.
    /// </summary>
    public string Model => (Answer ?? Records.FirstOrDefault(r => r.Operation == "chat") ?? Records.FirstOrDefault())?.Model ?? "";

    /// <summary>Provider of the model in <see cref="Model"/>.</summary>
    public string Provider => (Answer ?? Records.FirstOrDefault(r => r.Operation == "chat") ?? Records.FirstOrDefault())?.Provider ?? "";

    /// <summary>Whether the round ended with a model response.</summary>
    public bool Success => Answer is not null;

    /// <summary>
    /// Cost of the round including losers and abandoned calls. Null when it cannot be computed: a record that is paid for (a response,
    /// <c>abandoned</c>) has no price list (zero would understate the ledger), or the records have different currencies (a failover between
    /// price lists in USD and PLN; sum <see cref="Records"/> per currency in that case). An error record has no cost and is not counted.
    /// </summary>
    public decimal? Cost
    {
        get
        {
            var paid = Records.Where(r => r.Success || r.Operation == "abandoned").ToList();
            if (paid.Count == 0 || paid.Any(r => r.Cost is null)
                || paid.Select(r => r.Currency).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            {
                return null;
            }

            return paid.Sum(r => r.Cost!.Value);
        }
    }

    /// <summary>Cost of hedging losers and models abandoned in this round (part of <see cref="Cost"/>).</summary>
    public decimal AbandonedCost => Records.Where(r => r.Operation == "abandoned").Sum(r => r.Cost ?? 0m);

    /// <summary>Currency of <see cref="Cost"/> (null when the cost is unknown or in several currencies).</summary>
    public string? Currency => Cost is null ? null : Records.FirstOrDefault(r => r.Currency is not null)?.Currency;

    public long InputTokens => Records.Sum(r => r.InputTokens);

    public long CachedInputTokens => Records.Sum(r => r.CachedInputTokens);

    public long CacheWriteInputTokens => Records.Sum(r => r.CacheWriteInputTokens);

    public long OutputTokens => Records.Sum(r => r.OutputTokens);

    public long ReasoningTokens => Records.Sum(r => r.ReasoningTokens);

    /// <summary>Newly dropped reasoning blocks in this round; the sum over the rounds of a turn is the number of distinct dropped blocks.</summary>
    public long ThinkingDroppedBlocks => Records.Sum(r => r.ThinkingDroppedBlocks);

    /// <summary>Retries of the <c>Recover</c> mode in this round.</summary>
    public long ThinkingRecoverRetries => Records.Sum(r => r.ThinkingRecoverRetries);

    /// <summary>Requests rejected by the strict grammar and retried in this round.</summary>
    public long StrictGrammarRetries => Records.Sum(r => r.StrictGrammarRetries);

    /// <summary>Tools sent without strict in this round because the strict set was reduced after a grammar rejection.</summary>
    public long StrictGrammarDemotedTools => Records.Sum(r => r.StrictGrammarDemotedTools);
}

/// <summary>
/// Number of the current round in the async flow. It is set by the usage record layer (one per round, above failover) and inherited by the
/// layers below, including hedging tasks and interrupted calls that write an <c>abandoned</c> record.
/// </summary>
internal static class UsageRounds
{
    private static readonly AsyncLocal<Position?> CurrentRound = new();

    public static Position? Current => CurrentRound.Value;

    public static void Set(Position? round) => CurrentRound.Value = round;

    /// <summary>
    /// A round: number of the chat call in the process, number of the round within it (from 1) and call depth (1: called by the application,
    /// 2: a chat call made from inside another one, such as an LLM-based decision model or a tool that calls <c>ai.Chat</c> itself).
    /// </summary>
    public readonly record struct Position(long Call, int Round, int Depth);

    /// <summary>The record with a round number (when it does not have one yet).</summary>
    public static LlmUsageRecord Stamp(LlmUsageRecord record, Position? round) =>
        record.Round is null && round is { } r ? record with { Round = r.Round, CallSequence = r.Call, CallDepth = r.Depth } : record;
}

/// <summary>Sink for usage records (database writes, metrics, limits). A sink error never breaks the model call.</summary>
public interface ILlmUsageSink
{
    ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken);
}

/// <summary>
/// Records the usage of a component outside the chat pipeline (a decision model, a reranker) in the same way as records of chat models: to
/// the current <see cref="UsageScope"/> and to the <see cref="ILlmUsageSink"/> sinks from DI, with the payer taken from the async flow when
/// the record has none. Registered by <c>AddZiarno</c>. Without it the cost of decisions and reranking would not reach the application's
/// usage table.
/// </summary>
public interface ILlmUsageReporter
{
    ValueTask ReportAsync(LlmUsageRecord record, CancellationToken cancellationToken = default);
}

/// <summary>Distributes a record to scopes and sinks; shared by the chat pipeline and the components outside it.</summary>
/// <remarks>
/// The default payer (<see cref="Budgets.BudgetOptions.DefaultSubject"/>) is the one the budget charges when a call names no payer.
/// Without it the budget would hold a cost for that payer while the usage table held records without a tenant.
/// </remarks>
internal sealed partial class SinkUsageReporter(
    IEnumerable<ILlmUsageSink> sinks,
    ILogger logger,
    Budgets.BudgetSubject? defaultPayer = null,
    bool telemetryEnabled = true,
    AiAuditEmitter? audit = null) : ILlmUsageReporter
{
    private readonly ILlmUsageSink[] _sinks = [.. sinks];

    public ValueTask ReportAsync(LlmUsageRecord record, CancellationToken cancellationToken = default) =>
        ReportAsync(record, cancellationToken, payer: null);

    /// <summary>
    /// Distributes a record; the payer (tenant, user) comes from the call, from the current async flow or from the budget default. With
    /// <paramref name="exactPayer"/> only <paramref name="payer"/> counts, and null means "no payer" (a batch sent without one and collected by another process).
    /// </summary>
    public async ValueTask ReportAsync(LlmUsageRecord record, CancellationToken cancellationToken, Budgets.BudgetSubject? payer, bool exactPayer = false)
    {
        if (record.AiOperation is null && AiOperationScope.Current is { } aiOperation)
        {
            record = record with { AiOperation = aiOperation };
        }

        var subject = exactPayer ? payer : payer ?? Budgets.LlmBudget.Subject ?? defaultPayer;
        var attributionSubject = payer ?? (record.Tenant is null && record.User is null ? subject : null);
        if (record.Tenant is null && subject is not null)
        {
            record = record with { Tenant = subject.Tenant, User = record.User ?? subject.User };
        }

        record = record.WithAttribution(attributionSubject);

        // Records created inside a chat round (a hedging loser, a model abandoned after a timeout) get the number of that round.
        if (record.Operation is "chat" or "abandoned")
        {
            record = UsageRounds.Stamp(record, UsageRounds.Current);
        }

        // The summarizing call of conversation compaction goes through the regular chat pipeline of the summarizing task. Its responses are
        // recorded as "compaction" so that reports separate the cost of summaries from the conversation.
        if (record.Operation == "chat" && Compaction.UsageOperation.Current is { } operation)
        {
            record = record with { Operation = operation };
        }

        UsageScope.Report(record);

        // When telemetry is enabled, MEAI (OpenTelemetryChatClient / OpenTelemetryEmbeddingGenerator) itself records the
        // gen_ai.client.* metrics on the same "Ziarno" meter for chat, embeddings, compaction and interrupted chat rounds.
        // They are skipped here to avoid double counting; all operations outside MEAI are recorded (decisions,
        // reranking, moderation, speech, images, video, realtime, batches, token counting).
        if (telemetryEnabled && !IsMeaiMetered(record))
        {
            ZiarnoTelemetry.RecordUsageMetrics(record);
        }
        foreach (var sink in _sinks)
        {
            try
            {
                await sink.RecordAsync(record, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Includes TaskCanceledException from the sink's own timeout (HttpClient, database driver): the model call is already paid for,
                // so this must neither fail it nor keep the record from the remaining sinks.
                LogSinkFailed(logger, LoggedException.From(ex), sink.GetType().Name);
            }
        }
        if (audit is { Enabled: true }) await audit.ModelAsync(record, subject).ConfigureAwait(false);
    }

    private static bool IsMeaiMetered(LlmUsageRecord record) =>
        record.Operation is "chat" or "embeddings" or "compaction"
        || (record.Operation == "abandoned" && record.Round is not null);

    [LoggerMessage(Level = LogLevel.Warning, Message = "usage sink {Sink} threw an exception; skipping it")]
    private static partial void LogSinkFailed(ILogger logger, LoggedException exception, string sink);
}

/// <summary>
/// Scope that counts usage in the current async flow. All model calls inside it (including tool rounds and nested calls)
/// are added to the scope and to its parent scopes.
/// <code>
/// using var usage = UsageScope.Begin();
/// var response = await ai.Chat("ocr").GetResponseAsync&lt;Invoice&gt;(prompt);
/// log.LogInformation("OCR: {Cost} USD in {Calls} calls", usage.TotalCost, usage.Calls);
/// </code>
/// </summary>
public sealed class UsageScope : IDisposable
{
    private static readonly AsyncLocal<UsageScope?> CurrentScope = new();

    private readonly UsageScope? _parent;
    private readonly List<LlmUsageRecord> _records = [];
    private readonly Lock _lock = new();
    private static long callSequence;

    private readonly long _call;   // 0: a regular scope; > 0: the scope of one chat call (number of the call in the process)
    private readonly int _depth;   // how many chat call scopes are above this scope, including this one
    private int _rounds;
    private bool _disposed;
    private HashSet<string>? _callKeys;   // fingerprints counted once per chat call (dropped reasoning blocks)

    private UsageScope(UsageScope? parent, bool call = false)
    {
        _parent = parent;
        _call = call ? Interlocked.Increment(ref callSequence) : 0;
        _depth = (parent?._depth ?? 0) + (call ? 1 : 0);
    }

    public static UsageScope? Current => CurrentScope.Value;

    public static UsageScope Begin()
    {
        var scope = new UsageScope(CurrentScope.Value);
        CurrentScope.Value = scope;
        return scope;
    }

    /// <summary>Scope of one chat call (the call cost layer); counts rounds.</summary>
    internal static UsageScope BeginCall()
    {
        var scope = new UsageScope(CurrentScope.Value, call: true);
        CurrentScope.Value = scope;
        return scope;
    }

    /// <summary>The next round in the nearest chat call scope (call number, round number); null outside a call.</summary>
    internal static UsageRounds.Position? NextRound()
    {
        for (var scope = CurrentScope.Value; scope is not null; scope = scope._parent)
        {
            if (scope._call > 0 && !scope._disposed)
            {
                return new UsageRounds.Position(scope._call, Interlocked.Increment(ref scope._rounds), scope._depth);
            }
        }

        return null;
    }

    /// <summary>
    /// Returns how many of <paramref name="keys"/> have not been seen yet in the nearest chat call scope (one turn with all its tool
    /// rounds) and remembers them. Outside a chat call: the number of distinct keys.
    /// </summary>
    internal static int CountNewInCall(IReadOnlyCollection<string> keys)
    {
        for (var scope = CurrentScope.Value; scope is not null; scope = scope._parent)
        {
            if (scope._call > 0 && !scope._disposed)
            {
                lock (scope._lock)
                {
                    var seen = scope._callKeys ??= new HashSet<string>(StringComparer.Ordinal);
                    return keys.Count(seen.Add);
                }
            }
        }

        return keys.Distinct(StringComparer.Ordinal).Count();
    }

    /// <summary>
    /// Chat records grouped into rounds: successive model requests in a turn with tools, each with the model that answered, the cost and the
    /// tokens, including the hedging loser and the model abandoned before the failover of that round. Intended for an application's own ledger
    /// (pricing per round without splitting the stream). Works the same for <c>GetResponseAsync</c>
    /// and <c>GetStreamingResponseAsync</c>. A scope that covers several chat calls contains the rounds of each of them in order (numbered
    /// from 1 in every call). Records without a number are left out: embeddings, decision models (guard, tool selection) and
    /// reranking; they are in <see cref="Records"/> and in <see cref="TotalCost"/>. The same applies to chat calls made from inside
    /// another one (an LLM-based decision model, a tool that calls <c>ai.Chat</c> itself): they are in <see cref="Records"/> but not
    /// in the rounds of this scope (they are in the rounds of a scope opened inside the tool).
    /// </summary>
    public IReadOnlyList<UsageRound> Rounds =>
        // Records of one round may arrive out of order (a hedging loser writes its record after the winner, sometimes already during the
        // next round), so they are grouped by (call, round) and ordered by call and round number. Only calls opened directly in this scope
        // count (depth greater by one); nested ones do not get in between the rounds.
        [.. Records.Where(r => r.Round is not null && r.CallDepth == _depth + 1)
            .GroupBy(r => (r.CallSequence, Round: r.Round!.Value))
            .OrderBy(g => g.Key.CallSequence)
            .ThenBy(g => g.Key.Round)
            .Select(g => new UsageRound(g.Key.Round, [.. g.OrderBy(r => r.Operation == "chat" ? 0 : 1)]))];

    public IReadOnlyList<LlmUsageRecord> Records
    {
        get
        {
            lock (_lock)
            {
                return [.. _records];
            }
        }
    }

    public int Calls => Records.Count;

    public long InputTokens => Records.Sum(r => r.InputTokens);

    public long CachedInputTokens => Records.Sum(r => r.CachedInputTokens);

    public long OutputTokens => Records.Sum(r => r.OutputTokens);

    public long ReasoningTokens => Records.Sum(r => r.ReasoningTokens);

    /// <summary>
    /// Sum of the known costs (for a configuration with one currency; with several currencies use <see cref="CostByCurrency"/>). A call to a model
    /// without a price adds nothing, so check <see cref="UnpricedCalls"/> before you show 0 as "free".
    /// </summary>
    public decimal TotalCost => Records.Sum(r => r.Cost ?? 0m);

    /// <summary>Successful calls whose cost is not known, usually because the model has no price; local models without a price count as well.</summary>
    public int UnpricedCalls => Records.Count(r => r is { Success: true, Cost: null });

    public IReadOnlyDictionary<string, decimal> CostByCurrency =>
        Records.Where(r => r.Cost is not null)
            .GroupBy(r => r.Currency ?? "?")
            .ToDictionary(g => g.Key, g => g.Sum(r => r.Cost!.Value));

    /// <summary>
    /// Breakdown of the costs and telemetry origin of this scope: the main answer, the reliability overhead
    /// (<c>abandoned</c>) and auxiliary calls (<c>compaction</c>, <c>decision</c>, <c>rerank</c>, <c>moderation</c>,
    /// <c>embeddings</c>, nested chat), separately per currency and without turning a missing price into zero.
    /// </summary>
    public UsageCostBreakdown GetBreakdown() => UsageCostBreakdown.Build(Records, _depth);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (ReferenceEquals(CurrentScope.Value, this))
        {
            CurrentScope.Value = _parent;
        }
    }

    /// <summary>A model call of this scope was still running when the response was returned, so its cost is missing from the records.</summary>
    internal bool CostIncomplete { get; private set; }

    /// <summary>Marks the current scope and its parents, which cannot count on the late record either.</summary>
    internal static void MarkCostIncomplete()
    {
        for (var scope = CurrentScope.Value; scope is not null; scope = scope._parent)
        {
            scope.CostIncomplete = true;
        }
    }

    /// <summary>Restores the scope as the current one (for async iterators, which lose AsyncLocal after every yield).</summary>
    internal static void Enter(UsageScope scope)
    {
        if (!scope._disposed)
        {
            CurrentScope.Value = scope;
        }
    }

    /// <summary>
    /// Records the usage of a component outside the chat pipeline (a decision model, a reranker) in the current scope and its parents,
    /// so that <see cref="TotalCost"/> covers the whole call, not only the chat models.
    /// </summary>
    public static void Record(LlmUsageRecord record)
    {
        var payer = Budgets.LlmBudget.Subject;
        var attributionSubject = record.Tenant is null && record.User is null ? payer : null;
        if (record.Tenant is null && payer is not null)
            record = record with { Tenant = payer.Tenant, User = record.User ?? payer.User };
        Report(record.WithAttribution(attributionSubject));
    }

    internal static void Report(LlmUsageRecord record)
    {
        for (var scope = CurrentScope.Value; scope is not null; scope = scope._parent)
        {
            if (scope._disposed)
            {
                continue;
            }

            lock (scope._lock)
            {
                scope._records.Add(record);
            }
        }
    }
}

/// <summary>Default sink: one log line per call (category <c>Ziarno.Usage</c>).</summary>
internal sealed partial class LoggingUsageSink(ILoggerFactory loggerFactory) : ILlmUsageSink
{
    private readonly ILogger _logger = loggerFactory.CreateLogger("Ziarno.Usage");

    public ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken)
    {
        if (record.Success)
        {
            LogCall(
                _logger,
                record.Task,
                record.Model,
                record.Operation,
                record.InputTokens,
                record.CachedInputTokens,
                record.CacheWriteInputTokens,
                record.OutputTokens,
                record.ReasoningTokens,
                record.Cost is { } cost ? $"{cost.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture)} {record.Currency}" : "no price list",
                (long)record.Duration.TotalMilliseconds);
        }
        else if (record.Operation == "abandoned")
        {
            // Interrupted or unused, but paid for: logged with the cost so that the log matches the budget and the usage table.
            LogAbandoned(
                _logger,
                record.Task,
                record.Model,
                record.Error?.ToString() ?? "canceled",
                record.InputTokens,
                record.OutputTokens,
                record.Cost is { } cost ? $"{cost.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture)} {record.Currency}" : "no price list",
                (long)record.Duration.TotalMilliseconds);
        }
        else
        {
            LogFailure(_logger, record.Task, record.Model, record.Error, (long)record.Duration.TotalMilliseconds);
        }

        return ValueTask.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "{Task} → {Model} ({Operation}): input {Input} (cache {Cached}, cache write {CacheWrite}), output {Output} (reasoning {Reasoning}), cost {Cost}, {Ms} ms")]
    private static partial void LogCall(
        ILogger logger, string task, string model, string operation, long input, long cached, long cacheWrite, long output, long reasoning,
        string cost, long ms);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "{Task} → {Model}: call interrupted ({Reason}): input {Input}, output {Output} (estimated when the provider did not report it), cost {Cost}, {Ms} ms")]
    private static partial void LogAbandoned(ILogger logger, string task, string model, string reason, long input, long output, string cost, long ms);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Task} → {Model}: call failed ({Error}) after {Ms} ms")]
    private static partial void LogFailure(ILogger logger, string task, string model, LlmErrorKind? error, long ms);
}

/// <summary>Builds usage records from responses and distributes them to scopes and sinks.</summary>
internal sealed class UsageReporter(
    ZiarnoCatalog catalog,
    IEnumerable<ILlmUsageSink> sinks,
    TimeProvider time,
    ILogger logger,
    Budgets.BudgetSubject? defaultPayer = null,
    bool telemetryEnabled = true,
    AiAuditEmitter? audit = null)
{
    private readonly SinkUsageReporter _sinks = new(sinks, logger, defaultPayer, telemetryEnabled, audit);

    // A server fallback is still one request to the same provider. Only an unambiguous price in the payer’s currency can replace the route price.
    internal decimal? CostForBilledModel(ModelRoute route, string model, Pipeline.ChatAccounting charge)
    {
        if (route.Pricing is null || string.Equals(route.ModelId, model, StringComparison.OrdinalIgnoreCase)) return charge.Cost;
        decimal? price = null;
        UsageDetails? usage = null;
        foreach (var (alias, entry) in catalog.Options.Models)
        {
            if (!string.Equals(entry.Provider, route.Provider, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(entry.Model, model, StringComparison.OrdinalIgnoreCase)
                || catalog.PricingFor(alias) is not { } rate
                || !string.Equals(rate.Currency, route.Pricing.Currency, StringComparison.OrdinalIgnoreCase)) continue;
            var cost = rate.Calculate(usage ??= charge.ToUsage());
            if (price is not null && price != cost) return charge.Cost;
            price = cost;
        }

        return price ?? charge.Cost;
    }

    public LlmUsageRecord Success(
        TaskRoute route,
        AdditionalPropertiesDictionary? properties,
        string? providerModelId,
        UsageDetails? usage,
        TimeSpan duration,
        bool streaming)
    {
        var alias = properties?.TryGetValue(ZiarnoKeys.Model, out var m) == true && m is string modelAlias ? modelAlias : route.Primary.ModelAlias;
        var provider = properties?.TryGetValue(ZiarnoKeys.Provider, out var p) == true && p is string name ? name : route.Primary.Provider;
        var input = usage?.InputTokenCount ?? 0;
        var cached = usage?.CachedInputTokenCount ?? 0;
        var output = usage?.OutputTokenCount ?? 0;
        var written = ModelPricing.CacheWriteTokens(usage);
        var pricing = catalog.PricingFor(alias);
        var hasBilling = Pipeline.ChatUsageAccounting.TryRead(properties, alias, provider, out var billing);
        return new LlmUsageRecord
        {
            Task = route.Task,
            Model = alias,
            Provider = provider,
            ProviderModelId = providerModelId,
            Streaming = streaming,
            InputTokens = hasBilling ? billing.Input : input,
            CachedInputTokens = hasBilling ? billing.Cached : cached,
            CacheWriteInputTokens = hasBilling ? billing.Written : written,
            OutputTokens = hasBilling ? billing.Output : output,
            ReasoningTokens = hasBilling ? billing.Reasoning : usage?.ReasoningTokenCount ?? 0,
            TokenSource = hasBilling ? billing.Source : UsageTokenSource.Unknown,
            InputAudioTokens = usage?.InputAudioTokenCount ?? 0,
            OutputAudioTokens = usage?.OutputAudioTokenCount ?? 0,

            // Counters from the raw usage of the response; the record layer has already counted dropped blocks once per turn.
            ThinkingDroppedBlocks = Math.Max(0, usage?.AdditionalCounts?.GetValueOrDefault(ZiarnoKeys.ThinkingDroppedBlocks) ?? 0),
            ThinkingRecoverRetries = Math.Max(0, usage?.AdditionalCounts?.GetValueOrDefault(ZiarnoKeys.ThinkingRecoverRetries) ?? 0),
            StrictGrammarRetries = Math.Max(0, usage?.AdditionalCounts?.GetValueOrDefault(ZiarnoKeys.StrictGrammarRetries) ?? 0),
            StrictGrammarDemotedTools = Math.Max(0, usage?.AdditionalCounts?.GetValueOrDefault(ZiarnoKeys.StrictGrammarDemotedTools) ?? 0),

            // Same formula as the budget (ModelCostChatClient): a price list with a breakdown by kind and long context are computed identically.
            Cost = hasBilling ? billing.Cost : pricing?.Calculate(usage),
            Currency = hasBilling ? billing.Currency : pricing?.Currency,
            Duration = duration,
            Timestamp = time.GetUtcNow(),
        };
    }

    public LlmUsageRecord Failure(TaskRoute route, LlmException error, TimeSpan duration, bool streaming) => new()
    {
        Task = route.Task,
        // Alias from the error: guessing it by the provider's model name would confuse two aliases of the same model.
        Model = error.ModelAlias ?? route.Candidates.FirstOrDefault(c => c.ModelId == error.ProviderModel)?.ModelAlias ?? route.Primary.ModelAlias,
        Provider = error.Provider ?? route.Primary.Provider,
        Streaming = streaming,
        Success = false,
        Error = error.Kind,
        AuditGuardrail = error.ProviderGuardrail,
        AuditGuardrailPhase = error.ProviderGuardrailPhase,

        // Error before any response: zero tokens is determined by the library (the provider returned no usage), not reported by the provider.
        TokenSource = UsageTokenSource.Estimate,
        Duration = duration,
        Timestamp = time.GetUtcNow(),
    };

    /// <summary>
    /// An interrupted or unused call that the provider usually bills anyway: cancelled (the caller gave up, a hedging loser),
    /// no response within the timeout, a stream broken or abandoned before its end. The record has
    /// <c>Operation = "abandoned"</c>, <c>Success = false</c>, the usage (usually estimated) and the cost computed from the same usage that
    /// the budget settles, so the usage table matches the budget. <paramref name="error"/>: the kind of error for a timeout or
    /// a broken stream, null for a cancellation.
    /// </summary>
    public LlmUsageRecord Interrupted(TaskRoute route, ModelRoute model, UsageDetails usage, bool streaming, LlmErrorKind? error, TimeSpan duration) => new()
    {
        Task = route.Task,
        Model = model.ModelAlias,
        Provider = model.Provider,
        ProviderModelId = model.ModelId,
        Operation = "abandoned",
        Streaming = streaming,
        InputTokens = usage.InputTokenCount ?? 0,
        CachedInputTokens = usage.CachedInputTokenCount ?? 0,
        CacheWriteInputTokens = ModelPricing.CacheWriteTokens(usage),
        OutputTokens = usage.OutputTokenCount ?? 0,
        ReasoningTokens = usage.ReasoningTokenCount ?? 0,
        InputAudioTokens = usage.InputAudioTokenCount ?? 0,
        OutputAudioTokens = usage.OutputAudioTokenCount ?? 0,
        Cost = model.Pricing?.Calculate(usage),
        Currency = model.Pricing?.Currency,
        Duration = duration,
        Success = false,
        Error = error,
        Timestamp = time.GetUtcNow(),
    };

    /// <summary>
    /// A Batch API request: usage from the result, cost at the batch rate (<see cref="ModelPricing.CalculateBatch"/>),
    /// <c>Operation = "batch"</c>; duration 0, because the provider does not report the duration of a single request.
    /// </summary>
    public LlmUsageRecord BatchItem(string task, ModelRoute model, string? providerModelId, BatchAccounting billing, bool success, LlmErrorKind? error) => new()
    {
        Task = task,
        Model = model.ModelAlias,
        Provider = model.Provider,
        ProviderModelId = providerModelId,
        Operation = success ? "batch" : "abandoned",
        Success = success,
        Error = error,
        InputTokens = Math.Max(0, billing.Usage.InputTokenCount ?? 0),
        CachedInputTokens = Math.Max(0, billing.Usage.CachedInputTokenCount ?? 0),
        CacheWriteInputTokens = Math.Max(0, ModelPricing.CacheWriteTokens(billing.Usage)),
        OutputTokens = Math.Max(0, billing.Usage.OutputTokenCount ?? 0),
        ReasoningTokens = Math.Max(0, billing.Usage.ReasoningTokenCount ?? 0),
        InputAudioTokens = Math.Max(0, billing.Usage.InputAudioTokenCount ?? 0),
        OutputAudioTokens = Math.Max(0, billing.Usage.OutputAudioTokenCount ?? 0),
        AudioDurationMs = Math.Max(0, BatchCount(billing.Usage, ZiarnoKeys.AudioDurationMs)),
        Characters = Math.Max(0, BatchCount(billing.Usage, ZiarnoKeys.Characters)),
        Images = Math.Max(0, BatchCount(billing.Usage, ZiarnoKeys.Images)),
        TokenSource = billing.TokenSource,
        Cost = billing.Cost,
        Currency = billing.Currency,
        Timestamp = time.GetUtcNow(),
    };

    /// <summary>Confirmed rejection or non-execution of a batch request: a neutral record without a charge.</summary>
    public LlmUsageRecord BatchFailure(string task, ModelRoute model, LlmErrorKind? error) => new()
    {
        Task = task,
        Model = model.ModelAlias,
        Provider = model.Provider,
        ProviderModelId = model.ModelId,
        Operation = "batch",
        Success = false,
        Error = error,
        Timestamp = time.GetUtcNow(),
    };

    /// <summary>
    /// Speech synthesis or transcription: <paramref name="operation"/> is <c>text-to-speech</c> / <c>speech-to-text</c>, and for an
    /// interrupted synthesis (some lines already paid for) <c>abandoned</c> with the error. Cost from the model's price list (tokens, characters, minutes).
    /// </summary>
    public LlmUsageRecord Speech(
        string task, SpeechModelRoute model, string operation, UsageDetails? usage, long audioDurationMs, TimeSpan duration,
        LlmErrorKind? error = null)
    {
        var chars = usage?.AdditionalCounts?.TryGetValue(ZiarnoKeys.Characters, out var c) == true ? c : 0;
        var usageAudioMs = usage?.AdditionalCounts?.TryGetValue(ZiarnoKeys.AudioDurationMs, out var a) == true ? a : 0;
        // The audioDurationMs parameter is not used here (it may be a PCM length or a local estimate from the file size), and a token-billed
        // model is not promoted to UnitBilled when the provider omitted usage (fail closed).
        var unitBilled = (chars > 0 && (model.Pricing is null || model.Pricing.CharactersPerMillion is not null))
            || (usageAudioMs > 0 && (model.Pricing is null || model.Pricing.AudioInputPerMinute is not null));
        return new LlmUsageRecord
        {
            Task = task,
            Model = model.ModelAlias,
            Provider = model.Provider,
            ProviderModelId = model.ModelId,
            Operation = operation,
            InputTokens = usage?.InputTokenCount ?? 0,
            CachedInputTokens = usage?.CachedInputTokenCount ?? 0,
            OutputTokens = usage?.OutputTokenCount ?? 0,
            ReasoningTokens = usage?.ReasoningTokenCount ?? 0,
            InputAudioTokens = usage?.InputAudioTokenCount ?? 0,
            OutputAudioTokens = usage?.OutputAudioTokenCount ?? 0,
            Characters = chars,
            AudioDurationMs = audioDurationMs,
            TokenSource = ResolveMediaTokenSource(usage, unitBilled),
            Cost = usage is null ? null : model.Pricing?.Calculate(usage),
            Currency = model.Pricing?.Currency,
            Duration = duration,
            Success = error is null && !string.Equals(operation, "abandoned", StringComparison.Ordinal),
            Error = error,
            Timestamp = time.GetUtcNow(),
        };
    }

    /// <summary>
    /// Image generation or editing: <paramref name="operation"/> is <c>image-generation</c> / <c>image-edit</c>, and for
    /// interrupted work with some images already paid for, <c>abandoned</c> with the error. Cost from the price list (text and image tokens,
    /// a fixed price per image).
    /// </summary>
    public LlmUsageRecord Image(
        string task, ImageModelRoute model, string operation, UsageDetails? usage, TimeSpan duration, LlmErrorKind? error = null)
    {
        var images = usage?.AdditionalCounts?.TryGetValue(ZiarnoKeys.Images, out var img) == true ? img : 0;
        // ZiarnoImageGenerator always sets ZiarnoKeys.Images = count, so UnitBilled applies only to price lists with a PerImage rate.
        var unitBilled = images > 0 && model.Pricing?.PerImage is not null;
        return new LlmUsageRecord
        {
            Task = task,
            Model = model.ModelAlias,
            Provider = model.Provider,
            ProviderModelId = model.ModelId,
            Operation = operation,
            InputTokens = usage?.InputTokenCount ?? 0,
            CachedInputTokens = usage?.CachedInputTokenCount ?? 0,
            OutputTokens = usage?.OutputTokenCount ?? 0,
            ReasoningTokens = usage?.ReasoningTokenCount ?? 0,
            Images = images,
            TokenSource = ResolveMediaTokenSource(usage, unitBilled),
            Cost = usage is null ? null : model.Pricing?.Calculate(usage),
            Currency = model.Pricing?.Currency,
            Duration = duration,
            Success = error is null && !string.Equals(operation, "abandoned", StringComparison.Ordinal),
            Error = error,
            Timestamp = time.GetUtcNow(),
        };
    }

    /// <summary>
    /// Video clip generation: <c>Operation = "video-generation"</c>, cost from video tokens (Gemini Omni) or from the per-second rate
    /// for the resolution and audio (Veo 3.1).
    /// </summary>
    public LlmUsageRecord Video(
        string task, VideoModelRoute model, UsageDetails? usage, string? resolution, bool withAudio, TimeSpan duration, LlmErrorKind? error = null)
    {
        var videoMs = usage?.AdditionalCounts?.TryGetValue(ZiarnoKeys.VideoDurationMs, out var vms) == true ? vms : 0;
        var videos = usage?.AdditionalCounts?.TryGetValue(ZiarnoKeys.Videos, out var v) == true ? v : 0;
        // BuildUsage always sets VideoDurationMs and Videos, so UnitBilled applies only to price lists with a per-second rate.
        var unitBilled = videoMs > 0 && model.Pricing?.VideoRatePerSecond(resolution, withAudio) is not null;
        return new LlmUsageRecord
        {
            Task = task,
            Model = model.ModelAlias,
            Provider = model.Provider,
            ProviderModelId = model.ModelId,
            Operation = "video-generation",
            InputTokens = usage?.InputTokenCount ?? 0,
            CachedInputTokens = usage?.CachedInputTokenCount ?? 0,
            OutputTokens = usage?.OutputTokenCount ?? 0,
            ReasoningTokens = usage?.ReasoningTokenCount ?? 0,
            InputAudioTokens = usage?.InputAudioTokenCount ?? 0,
            OutputAudioTokens = usage?.OutputAudioTokenCount ?? 0,
            VideoDurationMs = videoMs,
            Videos = videos,
            TokenSource = ResolveMediaTokenSource(usage, unitBilled),
            Cost = usage is null ? null : model.Pricing?.CalculateVideo(usage, resolution, withAudio),
            Currency = model.Pricing?.Currency,
            Duration = duration,
            Success = error is null,
            Error = error,
            Timestamp = time.GetUtcNow(),
        };
    }

    private static UsageTokenSource ResolveMediaTokenSource(UsageDetails? usage, bool isUnitBilled)
    {
        if (usage is null)
        {
            return UsageTokenSource.Unknown;
        }

        var hasTokens = (usage.InputTokenCount ?? 0) > 0
            || (usage.OutputTokenCount ?? 0) > 0
            || (usage.InputAudioTokenCount ?? 0) > 0
            || (usage.OutputAudioTokenCount ?? 0) > 0
            || (usage.AdditionalCounts?.TryGetValue(ZiarnoKeys.ImageOutputTokens, out var imgOut) == true && imgOut > 0)
            || (usage.AdditionalCounts?.TryGetValue(ZiarnoKeys.VideoOutputTokens, out var vidOut) == true && vidOut > 0);
        if (hasTokens)
        {
            return UsageTokenSource.Provider;
        }

        return isUnitBilled ? UsageTokenSource.UnitBilled : UsageTokenSource.Unknown;
    }

    public LlmUsageRecord Embeddings(EmbeddingRoute route, UsageDetails? usage, TimeSpan duration, long estimatedInput = 0, int inputCount = 0)
    {
        var accounting = Pipeline.EmbeddingUsageAccounting.Resolve(route, usage, estimatedInput, inputCount);
        return new LlmUsageRecord
        {
            Task = "embeddings:" + route.Name,
            Model = route.Name,
            Provider = route.Provider,
            ProviderModelId = route.ModelId,
            Operation = "embeddings",
            InputTokens = accounting.InputTokens,
            TokenSource = accounting.TokenSource,
            Cost = accounting.Cost,
            Currency = route.Pricing?.Currency,
            Duration = duration,
            Timestamp = time.GetUtcNow(),
        };
    }

    /// <summary>Distributes a record; the payer (tenant, user) comes from the call or from the current async flow.</summary>
    public ValueTask ReportAsync(LlmUsageRecord record, CancellationToken cancellationToken, Budgets.BudgetSubject? payer = null, bool exactPayer = false) =>
        _sinks.ReportAsync(record, cancellationToken, payer, exactPayer);

    private static long BatchCount(UsageDetails usage, string key) => usage.AdditionalCounts?.GetValueOrDefault(key) ?? 0;
}
