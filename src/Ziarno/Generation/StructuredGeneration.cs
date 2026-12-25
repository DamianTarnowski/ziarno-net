using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Ziarno.Extraction;
using Ziarno.Tools;

namespace Ziarno.Generation;

/// <summary>Why the <see cref="StructuredGeneration.GenerateAsync{T}"/> loop ended.</summary>
[Experimental(ZiarnoDiagnostics.Generation)]
public enum GenerationStopReason
{
    /// <summary>
    /// The candidate passed all code validators and, when a critic is configured, was approved by it
    /// (<see cref="CriticStatus.Approved"/>). Exception: <see cref="GenerationOptions{T}.AcceptWhenCriticUnavailable"/> allows success
    /// with <see cref="CriticStatus.Unavailable"/>.
    /// </summary>
    Succeeded,

    /// <summary>The allowed number of repair rounds (<see cref="GenerationOptions{T}.MaxRepairRounds"/>) was used and errors remain.</summary>
    MaxRoundsReached,

    /// <summary>
    /// By estimate, the next call (generator, repair or critic) would not fit in <see cref="GenerationOptions{T}.MaxCost"/>;
    /// the result carries the best candidate so far, not approved.
    /// </summary>
    MaxCostReached,

    /// <summary>The model did not return a valid JSON object matching the schema.</summary>
    GenerationFailed,

    /// <summary>
    /// The candidate passed the validators, but the critic gave no verdict (the call failed after the pipeline's retries and failover, or
    /// it returned an unreadable response twice). The candidate is in the result but is not approved.
    /// A failed asynchronous validation also leaves the candidate unapproved.
    /// </summary>
    CriticUnavailable,

    /// <summary>
    /// The generator's response was truncated by the output token limit. A repair round with the same limit would not help, so the loop
    /// ends without one. Raise <c>MaxOutputTokens</c> or set <see cref="GenerationOptions{T}.MaxOutputTokensAfterTruncation"/>.
    /// </summary>
    OutputTruncated,
}

/// <summary>State of the critic's evaluation for a round or for the candidate chosen as the result.</summary>
[Experimental(ZiarnoDiagnostics.Generation)]
public enum CriticStatus
{
    /// <summary>No critic is configured (<see cref="GenerationOptions{T}.CriticTask"/> is empty).</summary>
    NotConfigured,

    /// <summary>
    /// A critic is configured but did not evaluate this candidate: code validators sent it to repair, there was no candidate,
    /// or the next call would exceed <see cref="GenerationOptions{T}.MaxCost"/>.
    /// </summary>
    NotEvaluated,

    /// <summary>The critic approved the candidate (no blocking issues).</summary>
    Approved,

    /// <summary>The critic rejected the candidate or reported a blocking issue; the candidate goes to repair.</summary>
    Rejected,

    /// <summary>
    /// The critic gave no verdict: a call error (network, limit, provider outage) after the pipeline's retries and failover, or two
    /// unreadable responses in a row. This is not a defect of the candidate, so it does not trigger a repair.
    /// </summary>
    Unavailable,
}

/// <summary>A single issue returned by the critic model according to the quality rubric.</summary>
[Experimental(ZiarnoDiagnostics.Generation)]
public sealed record CriticIssue(string Field, string Message, bool Blocking = true);

/// <summary>Structured verdict of the critic model in <see cref="StructuredGeneration.GenerateAsync{T}"/>.</summary>
[Experimental(ZiarnoDiagnostics.Generation)]
public sealed record CriticVerdict(
    [property: JsonRequired] bool Approved,
    string? Summary,
    CriticIssue[] Issues);

/// <summary>Record of a single generation or repair round, with issues and costs split between the generator and the critic.</summary>
[Experimental(ZiarnoDiagnostics.Generation)]
public sealed record GenerationRound<T>(
    int Round,
    string Task,
    string? Model,
    T? Value,
    IReadOnlyList<ExtractionIssue> ValidatorIssues,
    IReadOnlyList<ExtractionIssue> CriticIssues,
    IReadOnlyList<ExtractionIssue> AllIssues,
    decimal GeneratorCost,
    string? CriticModel,
    decimal CriticCost,
    string? Error)
{
    public decimal TotalCost => GeneratorCost + CriticCost;

    /// <summary>State of the critic's evaluation in this round.</summary>
    public CriticStatus CriticStatus { get; init; }

    /// <summary>Critic error in this round (the call or an unreadable verdict); null when the critic answered or was not called.</summary>
    public string? CriticError { get; init; }

    /// <summary>Cause of a round without a candidate: a model error, JSON that does not match the schema, or a response truncated by the output limit.</summary>
    public ExtractionFailure? Failure { get; init; }
}

/// <summary>
/// Final report of <see cref="StructuredGeneration.GenerateAsync{T}"/>: the best generated <typeparamref name="T"/> object,
/// whether it passed all gates, which errors from the initial round were fixed, and the total cost.
/// </summary>
[Experimental(ZiarnoDiagnostics.Generation)]
public sealed record GenerationResult<T>(
    T? Value,
    GenerationStopReason StopReason,
    IReadOnlyList<ExtractionIssue> Issues,
    IReadOnlyList<ExtractionIssue> InitialIssues,
    IReadOnlyList<ExtractionIssue> FixedIssues,
    IReadOnlyList<GenerationRound<T>> Rounds)
{
    /// <summary>
    /// The result is verified and ready to show: code validators reported no issues that send it to repair and, when a critic is configured,
    /// the verdict is <see cref="CriticStatus.Approved"/>. An unreadable verdict or a critic error gives <c>false</c>
    /// (<see cref="GenerationStopReason.CriticUnavailable"/>) unless the application enabled
    /// <see cref="GenerationOptions{T}.AcceptWhenCriticUnavailable"/>.
    /// </summary>
    public bool Succeeded => StopReason == GenerationStopReason.Succeeded
        && Value is not null
        && CriticStatus is CriticStatus.NotConfigured or CriticStatus.Approved or CriticStatus.Unavailable;

    /// <summary>State of the critic's evaluation for the candidate in <see cref="Value"/> (from the round it comes from).</summary>
    public CriticStatus CriticStatus { get; init; }

    public int RepairRoundsUsed => Rounds.Count(r => r.Round > 0);

    public decimal GeneratorCost => Rounds.Sum(r => r.GeneratorCost);

    public decimal CriticCost => Rounds.Sum(r => r.CriticCost);

    public decimal Cost => GeneratorCost + CriticCost;
}

/// <summary>Settings for generating content to a schema with validators, a critic and a repair loop.</summary>
[Experimental(ZiarnoDiagnostics.Generation)]
public sealed record GenerationOptions<T>
    where T : class
{
    /// <summary>Task from <c>Ziarno:Tasks</c> that creates the candidate in the initial round (for example <c>gpt-6.1-terra</c>).</summary>
    public required string Task { get; init; }

    /// <summary>Optional separate task from <c>Ziarno:Tasks</c> for repair rounds; by default the same as <see cref="Task"/>.</summary>
    public string? RepairTask { get; init; }

    /// <summary>
    /// Optional initial candidate (for example a previously saved draft, or an object with a detected error to repair):
    /// round 0 checks it with the validators and the critic without calling the generator, and later rounds repair the errors found.
    /// </summary>
    public T? InitialCandidate { get; init; }

    /// <summary>Deterministic code validator (no model cost, milliseconds): answer key arithmetic, distractor consistency, checksums.</summary>
    public Func<T, IReadOnlyList<ExtractionIssue>>? Validate { get; init; }

    /// <summary>
    /// An asynchronous check of the candidate. A temporary <see cref="LlmException"/> keeps the candidate available with
    /// <see cref="GenerationStopReason.CriticUnavailable"/>. Authorization and budget errors propagate to the caller.
    /// </summary>
    public Func<T, CancellationToken, ValueTask<IReadOnlyList<ExtractionIssue>>>? ValidateAsync { get; init; }

    /// <summary>
    /// Optional task from <c>Ziarno:Tasks</c> acting as the quality critic (for example a second model that checks the rubric). The verdict uses
    /// structured output with a schema (strict where the provider supports it). When a critic is set, success requires its
    /// approval (<see cref="CriticStatus.Approved"/>).
    /// </summary>
    public string? CriticTask { get; init; }

    /// <summary>Quality rubric passed to the critic model.</summary>
    public string? CriticRubric { get; init; }

    /// <summary>
    /// Whether to run the costly critic even when issues from deterministic code validators already send the candidate to
    /// repair (<see cref="NeedsRepair"/>). Default <c>false</c>: code catches hard errors first at no cost, and the critic evaluates
    /// a candidate that meets the code invariants.
    /// </summary>
    public bool RunCriticWhenCodeFails { get; init; }

    /// <summary>
    /// Whether to allow success without a critic verdict when a critic is configured but unavailable (a call error after retries
    /// and failover, or two unreadable responses). Default <c>false</c>: the result ends with
    /// <see cref="GenerationStopReason.CriticUnavailable"/> and <see cref="GenerationResult{T}.Succeeded"/> = <c>false</c>. With
    /// <c>true</c>, a candidate that passed the validators is a success with <see cref="GenerationResult{T}.CriticStatus"/> =
    /// <see cref="CriticStatus.Unavailable"/>, and the application decides whether such a result can be shown.
    /// </summary>
    public bool AcceptWhenCriticUnavailable { get; init; }

    /// <summary>Maximum number of repair rounds after the initial round (default 2; allowed 0..10).</summary>
    public int MaxRepairRounds { get; init; } = 2;

    /// <summary>
    /// Output token limit of the generator after a response truncated by the limit: the next round (which uses one of
    /// <see cref="MaxRepairRounds"/>) repeats the same request with this limit, and the higher limit stays until the end of the loop. Default null:
    /// truncation ends the loop with <see cref="GenerationStopReason.OutputTruncated"/>, because a repair with the same limit only pays twice.
    /// </summary>
    public int? MaxOutputTokensAfterTruncation { get; init; }

    /// <summary>
    /// Optional cost cap for the whole call (generator plus critic, in the pricing currency). Before every paid call
    /// (generator, repair, critic, critic retry) the loop checks whether the amount spent plus the estimate of that call fits in the cap;
    /// if not, it ends with <see cref="GenerationStopReason.MaxCostReached"/>. The estimate is the input from the Ziarno token counter
    /// (<c>ai.Tokens(task)</c>) priced for the task's primary model, plus the output of the last call in the same role
    /// (generator or critic; before the role's first call, of the last call overall; before the first call in the loop, 0).
    /// This is a soft limit, accurate to one call: the first call can exceed the cap by its output (response and reasoning
    /// tokens are not known before the call), and failover to a more expensive model can exceed it by the price difference. For a hard
    /// money limit use the Ziarno budget (<c>ILlmBudget</c>), which reserves the cost before the call.
    /// </summary>
    public decimal? MaxCost { get; init; }

    /// <summary>Chat options for the generator (instructions, reasoning); the loop sets the response format with the schema.</summary>
    public ChatOptions? ChatOptions { get; init; }

    /// <summary>Optional chat options for the critic.</summary>
    public ChatOptions? CriticChatOptions { get; init; }

    /// <summary>
    /// Condition that sends a candidate to repair; by default any issue with severity <see cref="IssueLevel.Error"/>. It receives the issues
    /// of the validators and the critic. A critic rejection (<see cref="CriticStatus.Rejected"/>) always sends the candidate to repair,
    /// because a rejected candidate cannot be a success.
    /// </summary>
    public Func<IReadOnlyList<ExtractionIssue>, bool>? NeedsRepair { get; init; }
}

/// <summary>
/// Generation of structured content (exercise step, interactive block, scenario, rubric) with deterministic code validators,
/// an optional second model as a critic, and a bounded repair loop.
/// <para>Unlike <see cref="StructuredExtraction.ExtractAsync{T}"/> (where the second attempt deliberately does not see the first,
/// so that it does not invent a number that fits a checksum), a repair round here receives its previous JSON, the validator errors and
/// the critic's issues, and returns the whole corrected <c>T</c>, keeping the conversation prefix for the provider's cache.</para>
/// <para>Call errors: an exceeded budget (<see cref="LlmErrorKind.BudgetExceeded"/>), missing authentication or permissions
/// (<see cref="LlmErrorKind.Unauthorized"/>) and cancellation propagate to the caller. Other generator errors use up a round; a critic
/// error does not use up a repair round and does not send the candidate to repair; it gives <see cref="CriticStatus.Unavailable"/>.</para>
/// </summary>
public static class StructuredGeneration
{
    private const string GeneratorRole = "generator";
    private const string CriticRole = "critic";

    [Experimental(ZiarnoDiagnostics.Generation)]
    public static async Task<GenerationResult<T>> GenerateAsync<T>(
        this IZiarno ai,
        IEnumerable<ChatMessage> messages,
        JsonSerializerOptions serializerOptions,
        GenerationOptions<T> options,
        CancellationToken cancellationToken = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(ai);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(serializerOptions);
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(options.Task))
        {
            throw new ArgumentException("GenerationOptions.Task is required.", nameof(options));
        }

        if (options.MaxRepairRounds is < 0 or > 10)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxRepairRounds, "MaxRepairRounds must be in the range 0..10.");
        }

        if (options.MaxCost is < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxCost, "MaxCost must not be negative.");
        }

        if (!string.IsNullOrWhiteSpace(options.CriticTask) && string.IsNullOrWhiteSpace(options.CriticRubric))
        {
            throw new ArgumentException("When CriticTask is set, also provide CriticRubric.", nameof(options));
        }

        if (options.MaxOutputTokensAfterTruncation is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxOutputTokensAfterTruncation, "MaxOutputTokensAfterTruncation must be positive.");
        }

        // Before a paid call: a misspelled task of the critic or of the repair would otherwise show up only after the first paid answer.
        foreach (var task in new[] { options.Task, options.RepairTask, options.CriticTask }.Where(t => !string.IsNullOrWhiteSpace(t)))
        {
            _ = ai.Route(task!);
        }

        // Before a paid call: without type metadata there is neither a schema nor a way to read the response.
        StructuredOutputs.EnsureTypeInfo<T>(serializerOptions, nameof(GenerateAsync));
        serializerOptions = Providers.ModelJson.InAnyOrder(serializerOptions);

        // C# 15 union in T: a schema with a "case" field and reading with a case classifier; types without a union give null and use the MEAI path.
        var unions = Tools.UnionJson.ForStructuredOutput<T>(serializerOptions);
        var typeInfo = serializerOptions.GetTypeInfo(typeof(T))
            ?? throw new InvalidOperationException($"There is no JSON metadata for type {typeof(T).Name} in the supplied serializer options.");

        var baseMessages = messages as IList<ChatMessage> ?? [.. messages];
        var conversation = new List<ChatMessage>(baseMessages);
        var needsRepair = options.NeedsRepair ?? (static issues => issues.Any(i => i.Level == IssueLevel.Error));
        var repairTask = string.IsNullOrWhiteSpace(options.RepairTask) ? options.Task : options.RepairTask!;
        var criticConfigured = !string.IsNullOrWhiteSpace(options.CriticTask);
        var notRunStatus = criticConfigured ? CriticStatus.NotEvaluated : CriticStatus.NotConfigured;
        var costs = new GenerationCostGate(ai, options.MaxCost);

        var rounds = new List<GenerationRound<T>>();
        var initialSyncCount = 0;
        HashSet<int>? incompleteValidators = null;
        var stopReason = GenerationStopReason.GenerationFailed;
        int? raisedOutputLimit = null;

        for (var roundIndex = 0; roundIndex <= options.MaxRepairRounds; roundIndex++)
        {
            var currentTask = roundIndex == 0 ? options.Task : repairTask;
            T? candidate;
            string? generatorModel = null;
            var generatorCost = 0m;
            string? generatorError = null;
            var malformedOutput = false;
            string? responseText = null;
            ExtractionFailure? failure = null;
            int? usedOutputLimit = null;

            if (roundIndex == 0 && options.InitialCandidate is not null)
            {
                candidate = options.InitialCandidate;
                generatorModel = "initial";
            }
            else
            {
                var chatOptions = options.ChatOptions?.Clone();
                // A higher limit after truncation, unless this round's task (for example RepairTask) already has a higher one.
                if (raisedOutputLimit is { } raised
                    && !(StructuredOutputs.OutputLimit(ai, currentTask, chatOptions, null) is { } own && own >= raised))
                {
                    chatOptions ??= new ChatOptions();
                    chatOptions.MaxOutputTokens = raised;
                }

                if (!costs.TryAdmit(currentTask, GeneratorRole, conversation, chatOptions))
                {
                    stopReason = GenerationStopReason.MaxCostReached;
                    break;
                }

                using var usage = UsageScope.Begin();
                try
                {
                    var response = unions is not null
                        ? await unions.GetResponseAsync<T>(ai.Chat(currentTask), conversation, chatOptions, cancellationToken).ConfigureAwait(false)
                        : await ai.Chat(currentTask).GetResponseAsync<T>(
                            conversation,
                            serializerOptions,
                            chatOptions,
                            useJsonSchemaResponseFormat: true,
                            cancellationToken).ConfigureAwait(false);

                    generatorModel = response.GetModelAlias();
                    generatorCost = costs.Record(currentTask, GeneratorRole, response, usage);

                    responseText = response.Text;
                    var parsed = StructuredOutputs.TryRead(response, serializerOptions, unions, out candidate) && candidate is not null;
                    var mismatch = parsed ? StructuredOutputs.Mismatch<T>(response, serializerOptions, unions) : null;
                    if (!parsed || mismatch is not null)
                    {
                        candidate = null;
                        if (!parsed && StructuredOutputs.IsTruncated(response))
                        {
                            failure = ExtractionFailure.OutputTruncated;
                            usedOutputLimit = StructuredOutputs.OutputLimit(ai, currentTask, chatOptions, generatorModel);
                            generatorError = "Model: " + StructuredOutputs.TruncatedMessage(response, usedOutputLimit) + ".";
                        }
                        else
                        {
                            failure = ExtractionFailure.InvalidJson;
                            malformedOutput = true;
                            generatorError = (ZiarnoTexts.Polish
                                ? "Model nie zwrócił poprawnego obiektu JSON zgodnego ze schematem"
                                : "The model did not return a valid JSON object matching the schema") + (mismatch is null ? "." : $": {mismatch}.");
                        }
                    }
                }
                catch (LlmException ex) when (!MustPropagate(ex, cancellationToken))
                {
                    candidate = null;
                    generatorCost = costs.RecordFailed(usage);
                    generatorError = $"{ex.Kind}: {ex.Message}";
                    failure = ex.Kind == LlmErrorKind.OutputTruncated ? ExtractionFailure.OutputTruncated : ExtractionFailure.ModelError;
                    if (failure == ExtractionFailure.OutputTruncated)
                    {
                        usedOutputLimit = StructuredOutputs.OutputLimit(ai, currentTask, chatOptions, null);
                    }
                }
            }

            if (candidate is null)
            {
                var failedIssue = new ExtractionIssue("", generatorError ?? "The object could not be generated.");
                rounds.Add(new GenerationRound<T>(
                    Round: roundIndex,
                    Task: currentTask,
                    Model: generatorModel,
                    Value: null,
                    ValidatorIssues: [failedIssue],
                    CriticIssues: [],
                    AllIssues: [failedIssue],
                    GeneratorCost: generatorCost,
                    CriticModel: null,
                    CriticCost: 0m,
                    Error: generatorError) { CriticStatus = notRunStatus, Failure = failure });

                if (failure == ExtractionFailure.OutputTruncated)
                {
                    // Truncated by the limit: the same round with the same limit would only pay twice. Retry only with the higher limit
                    // from the options, in the next round, without asking for valid JSON in the conversation.
                    if (options.MaxOutputTokensAfterTruncation is { } next && (usedOutputLimit is not { } used || next > used)
                        && roundIndex < options.MaxRepairRounds)
                    {
                        raisedOutputLimit = next;
                        continue;
                    }

                    // A separate repair task (RepairTask) may have a higher limit, so the next round goes to it (without asking for
                    // valid JSON: truncation is not a format error).
                    if (roundIndex == 0 && !string.Equals(repairTask, options.Task, StringComparison.Ordinal) && roundIndex < options.MaxRepairRounds
                        && !(usedOutputLimit is { } own && StructuredOutputs.OutputLimit(ai, repairTask, options.ChatOptions, null) is { } repairLimit && repairLimit <= own))
                    {
                        continue;
                    }

                    stopReason = GenerationStopReason.OutputTruncated;
                    break;
                }

                if (roundIndex >= options.MaxRepairRounds)
                {
                    stopReason = GenerationStopReason.GenerationFailed;
                    break;
                }

                // Ask for valid JSON only when the model actually returned something. A transport error (network, 5xx after retries
                // and failover) is not the model's fault, so the next round repeats the same request without a misleading message in the conversation.
                if (malformedOutput)
                {
                    conversation.Add(new ChatMessage(
                        ChatRole.User,
                        (ZiarnoTexts.Polish
                            ? $"Poprzednia próba nie zwróciła poprawnego obiektu JSON ({generatorError}). Zwróć pełny, poprawny obiekt zgodny ze schematem."
                            : $"The previous attempt did not return a valid JSON object ({generatorError}). Return a complete, valid object that matches the schema.")));
                }

                continue;
            }

            var (validatorIssues, notChecked, syncCount) = await RunValidatorsAsync(candidate, options, cancellationToken).ConfigureAwait(false);
            if (roundIndex == 0)
            {
                initialSyncCount = syncCount;
            }

            if (notChecked is not null)
            {
                (incompleteValidators ??= []).Add(roundIndex);
            }

            var validatorsDemandRepair = needsRepair(validatorIssues);

            var critic = new CriticOutcome(notRunStatus, [], null, 0m, null, CostLimited: false);
            if (criticConfigured && notChecked is null && (!validatorsDemandRepair || options.RunCriticWhenCodeFails))
            {
                var candidateJsonForCritic = CandidateJson(candidate, typeInfo, responseText, unions is not null);
                critic = await RunCriticAsync(
                    ai,
                    options.CriticTask!,
                    options.CriticRubric!,
                    baseMessages,
                    candidateJsonForCritic,
                    options.CriticChatOptions,
                    costs,
                    cancellationToken).ConfigureAwait(false);
            }

            var combinedIssues = CombineIssues(validatorIssues, critic.Issues);
            rounds.Add(new GenerationRound<T>(
                Round: roundIndex,
                Task: currentTask,
                Model: generatorModel,
                Value: candidate,
                ValidatorIssues: validatorIssues,
                CriticIssues: critic.Issues,
                AllIssues: notChecked is null ? combinedIssues : [.. combinedIssues, notChecked],
                GeneratorCost: generatorCost,
                CriticModel: critic.Model,
                CriticCost: critic.Cost,
                Error: null)
            {
                CriticStatus = critic.Status,
                CriticError = critic.Error,
            });

            if (critic.CostLimited)
            {
                stopReason = GenerationStopReason.MaxCostReached;
                break;
            }

            // AcceptWhenCriticUnavailable applies only after the validators have checked the candidate.
            if (notChecked is not null && !validatorsDemandRepair)
            {
                stopReason = GenerationStopReason.CriticUnavailable;
                break;
            }

            // A critic without a verdict is not a defect of the candidate: no repair and no success (unless the application explicitly allows it).
            if (critic.Status == CriticStatus.Unavailable && !validatorsDemandRepair)
            {
                stopReason = options.AcceptWhenCriticUnavailable
                    ? GenerationStopReason.Succeeded
                    : GenerationStopReason.CriticUnavailable;
                break;
            }

            var repairIssues = critic.Status == CriticStatus.Unavailable ? validatorIssues : combinedIssues;
            var repair = validatorsDemandRepair || critic.Status == CriticStatus.Rejected || needsRepair(repairIssues);
            if (!repair)
            {
                stopReason = GenerationStopReason.Succeeded;
                break;
            }

            if (roundIndex >= options.MaxRepairRounds)
            {
                stopReason = GenerationStopReason.MaxRoundsReached;
                break;
            }

            var serializedCandidate = CandidateJson(candidate, typeInfo, responseText, unions is not null);
            conversation.Add(new ChatMessage(ChatRole.Assistant, serializedCandidate));
            conversation.Add(new ChatMessage(ChatRole.User, BuildRepairPrompt(roundIndex + 1, repairIssues)));
        }

        var initialIssues = rounds.Count > 0 ? rounds[0].AllIssues : [];

        var bestRound = stopReason == GenerationStopReason.Succeeded
            ? rounds.Last(r => r.Value is not null)
            // A round with validator issues usually did not reach the critic, so its shorter list of errors does not mean that it is better.
            : rounds.Where(r => r.Value is not null)
                .OrderBy(r => needsRepair(r.ValidatorIssues))
                .ThenBy(r => r.AllIssues.Count(i => i.Level == IssueLevel.Error))
                .ThenBy(r => StructuredExtraction.Penalty(r.AllIssues))
                .ThenByDescending(r => r.Round)
                .FirstOrDefault();

        if (bestRound?.Value is null)
        {
            var failureIssues = rounds.Count > 0
                ? rounds[^1].AllIssues
                : stopReason == GenerationStopReason.MaxCostReached
                    ? [new ExtractionIssue("", "The first generator call would exceed MaxCost; no candidate was generated.")]
                    : [new ExtractionIssue("", "No round generated an object matching the schema.")];
            return new GenerationResult<T>(
                Value: null,
                StopReason: stopReason,
                Issues: failureIssues,
                InitialIssues: initialIssues,
                FixedIssues: [],
                Rounds: rounds) { CriticStatus = notRunStatus };
        }

        var finalIssues = bestRound.AllIssues;
        // An issue can only count as fixed after the relevant check has run again.
        var recheckedIssues = incompleteValidators?.Contains(bestRound.Round) == true
            ? [.. rounds[0].ValidatorIssues.Take(initialSyncCount)]
            : bestRound.CriticStatus is CriticStatus.NotEvaluated or CriticStatus.Unavailable
                ? rounds[0].ValidatorIssues
                : initialIssues;
        var fixedIssues = ComputeFixedIssues(recheckedIssues, finalIssues);

        return new GenerationResult<T>(
            Value: bestRound.Value,
            StopReason: stopReason,
            Issues: finalIssues,
            InitialIssues: initialIssues,
            FixedIssues: fixedIssues,
            Rounds: rounds) { CriticStatus = bestRound.CriticStatus };
    }

    /// <summary>
    /// Errors that the loop does not swallow: the application budget was exceeded, authentication or permissions are missing, or the
    /// caller canceled. Other kinds (network, 5xx, provider limit, content filter), after the pipeline's retries and failover, become the round's result.
    /// </summary>
    private static bool MustPropagate(LlmException ex, CancellationToken cancellationToken) =>
        ex.Kind is LlmErrorKind.BudgetExceeded or LlmErrorKind.Unauthorized || cancellationToken.IsCancellationRequested;

    /// <summary>Keep validation failures separate from actionable findings sent for repair.</summary>
    private static async ValueTask<(IReadOnlyList<ExtractionIssue> Issues, ExtractionIssue? NotChecked, int SyncCount)> RunValidatorsAsync<T>(
        T candidate,
        GenerationOptions<T> options,
        CancellationToken ct)
        where T : class
    {
        var list = new List<ExtractionIssue>();
        if (options.Validate is not null)
        {
            var syncIssues = options.Validate(candidate);
            if (syncIssues is { Count: > 0 })
            {
                list.AddRange(syncIssues);
            }
        }

        var syncCount = list.Count;
        if (options.ValidateAsync is not null)
        {
            try
            {
                var asyncIssues = await options.ValidateAsync(candidate, ct).ConfigureAwait(false);
                if (asyncIssues is { Count: > 0 })
                {
                    list.AddRange(asyncIssues);
                }
            }
            catch (LlmException ex) when (!MustPropagate(ex, ct))
            {
                var field = ZiarnoTexts.Polish ? "walidator" : "validator";
                var warning = ZiarnoTexts.Polish
                    ? $"[walidator] Nie udało się sprawdzić kandydata ({ex.Kind}: {ex.Message})."
                    : $"[validator] Could not validate the candidate ({ex.Kind}: {ex.Message}).";
                return (list, new ExtractionIssue(field, warning, IssueLevel.Warning), syncCount);
            }
        }

        return (list, null, syncCount);
    }

    private readonly record struct CriticOutcome(
        CriticStatus Status,
        IReadOnlyList<ExtractionIssue> Issues,
        string? Model,
        decimal Cost,
        string? Error,
        bool CostLimited);

    /// <summary>How many times the critic is asked when its response cannot be read as a verdict (the first attempt plus one retry).</summary>
    private const int CriticAttempts = 2;

    private static async Task<CriticOutcome> RunCriticAsync(
        IZiarno ai,
        string criticTask,
        string rubric,
        IList<ChatMessage> originalPrompt,
        string candidateJson,
        ChatOptions? criticChatOptions,
        GenerationCostGate costs,
        CancellationToken ct)
    {
        var promptSummary = string.Join(
            "\n",
            originalPrompt
                .Where(m => m.Role == ChatRole.User && !string.IsNullOrWhiteSpace(m.Text))
                .Select(m => m.Text));

        var effectiveOptions = criticChatOptions?.Clone() ?? new ChatOptions();
        var baseInstr = string.IsNullOrWhiteSpace(effectiveOptions.Instructions) ? "" : effectiveOptions.Instructions + "\n\n";
        effectiveOptions.Instructions =
            baseInstr +
            (ZiarnoTexts.Polish
                ? "Jesteś niezależnym krytykiem jakości wygenerowanej treści strukturalnej. Oceń wyłącznie zgodność kandydata z rubryką i zadaniem. "
                : "You are an independent critic of the quality of generated structured content. Judge only whether the candidate complies with the rubric and the task. ") +
            (ZiarnoTexts.Polish
                ? "Jeśli wszystko spełnia rubrykę, zwróć approved=true i pustą tablicę issues. Jeśli coś wymaga poprawy, zwróć approved=false i konkretne uwagi ze wskazaniem pola.\n"
                : "If everything meets the rubric, return approved=true and an empty issues array. If something needs improvement, return approved=false and specific issues that name the field.\n") +
            UntrustedData.Instructions;

        var criticUserText = new StringBuilder()
            .AppendLine((ZiarnoTexts.Polish ? "Zadanie wejściowe:" : "Input task:"))
            .AppendLine(UntrustedData.Wrap(promptSummary, ZiarnoTexts.Polish ? "zadanie_wejsciowe" : "input_task"))
            .AppendLine()
            .AppendLine((ZiarnoTexts.Polish ? "Rubryka jakości:" : "Quality rubric:"))
            .AppendLine(rubric)
            .AppendLine()
            .AppendLine((ZiarnoTexts.Polish ? "Kandydat JSON do oceny:" : "JSON candidate to evaluate:"))
            .AppendLine(UntrustedData.Wrap(candidateJson, ZiarnoTexts.Polish ? "kandydat_json" : "candidate_json"))
            .ToString();

        IList<ChatMessage> criticMessages = [new ChatMessage(ChatRole.User, criticUserText)];
        var cost = 0m;
        string? model = null;
        string? error = null;

        for (var attempt = 0; attempt < CriticAttempts; attempt++)
        {
            var attemptOptions = effectiveOptions.Clone();
            if (!costs.TryAdmit(criticTask, CriticRole, criticMessages, attemptOptions))
            {
                return new CriticOutcome(CriticStatus.NotEvaluated, [], model, cost, error, CostLimited: true);
            }

            ChatResponse<CriticVerdict> response;
            using var usage = UsageScope.Begin();
            try
            {
                // The verdict uses structured output with the CriticVerdict schema: OpenAI and Anthropic receive it in strict mode
                // (StrictSchema), Gemini as responseJsonSchema.
                response = await ai.Chat(criticTask).GetResponseAsync<CriticVerdict>(
                    criticMessages,
                    GenerationJson.Options,
                    attemptOptions,
                    useJsonSchemaResponseFormat: true,
                    ct).ConfigureAwait(false);
            }
            catch (LlmException ex) when (!MustPropagate(ex, ct))
            {
                // The Ziarno pipeline has already retried and switched to a fallback model; another attempt here would not help.
                cost += costs.RecordFailed(usage);
                error = $"{ex.Kind}: {ex.Message}";
                return Unavailable((ZiarnoTexts.Polish
                    ? $"Nie udało się wywołać krytyka ({error})."
                    : $"The critic could not be called ({error})."));
            }

            cost += costs.Record(criticTask, CriticRole, response, usage);
            model = response.GetModelAlias() ?? model;

            // JSON without the decision or with an empty issue is not a verdict: approving or rejecting on it would be a guess.
            // An approval without the list of issues is not one either, but a rejection without it is clear, and the reason is in the summary.
            if (StructuredOutputs.TryRead(response, GenerationJson.Options, null, out var verdict))
            {
                if (verdict is { Approved: false, Issues: null })
                {
                    verdict = verdict with { Issues = [] };
                }

                if (verdict is { Issues: { } issues } && issues.All(i => i is { Message: not null }))
                {
                    return MapVerdict(verdict, model, cost);
                }
            }

            if (StructuredOutputs.IsTruncated(response))
            {
                // The verdict was truncated by the output limit; asking again with the same limit would not help.
                error = CriticName + ": " + StructuredOutputs.TruncatedMessage(response, StructuredOutputs.OutputLimit(ai, criticTask, attemptOptions, model)) + ".";
                return Unavailable(error);
            }

            error = (ZiarnoTexts.Polish
                ? "Krytyk nie zwrócił czytelnego werdyktu JSON."
                : "The critic did not return a readable JSON verdict.");
        }

        return Unavailable((ZiarnoTexts.Polish
            ? $"Krytyk {CriticAttempts} razy nie zwrócił czytelnego werdyktu JSON."
            : $"The critic failed {CriticAttempts} times to return a readable JSON verdict."));

        CriticOutcome Unavailable(string message) => new(
            CriticStatus.Unavailable,
            [new ExtractionIssue(CriticField, (ZiarnoTexts.Polish
                ? $"[krytyk] {message} Kandydat nie został oceniony."
                : $"[critic] {message} The candidate was not evaluated."), IssueLevel.Warning)],
            model,
            cost,
            error,
            CostLimited: false);
    }

    /// <summary>
    /// Preserve the original JSON for unions because serializing the value again can lose the "case" property.
    /// Fall back to the original text if an empty <see cref="JsonElement"/> or a malformed character prevents serialization.
    /// </summary>
    internal static string CandidateJson<T>(T candidate, System.Text.Json.Serialization.Metadata.JsonTypeInfo typeInfo, string? responseText, bool hasUnion)
    {
        if (hasUnion && responseText is not null)
        {
            return responseText;
        }

        try
        {
            return JsonSerializer.Serialize(candidate, typeInfo);
        }
        catch (Exception ex) when (responseText is not null && ex is InvalidOperationException or ArgumentException)
        {
            return responseText!;
        }
    }

    private static string CriticField => ZiarnoTexts.Polish ? "krytyk" : "critic";

    private static string CriticName => ZiarnoTexts.Polish ? "Krytyk" : "Critic";

    private static CriticOutcome MapVerdict(CriticVerdict verdict, string? model, decimal cost)
    {
        if (verdict.Approved && verdict.Issues.All(i => !i.Blocking))
        {
            var nonBlocking = verdict.Issues.Select(i => new ExtractionIssue(
                string.IsNullOrWhiteSpace(i.Field) ? CriticField : i.Field,
                $"[{CriticField}] {i.Message}",
                IssueLevel.Info)).ToList();
            return new CriticOutcome(CriticStatus.Approved, nonBlocking, model, cost, null, CostLimited: false);
        }

        var mapped = new List<ExtractionIssue>();
        foreach (var ci in verdict.Issues)
        {
            mapped.Add(new ExtractionIssue(
                string.IsNullOrWhiteSpace(ci.Field) ? CriticField : ci.Field,
                $"[{CriticField}] {ci.Message}",
                ci.Blocking ? IssueLevel.Error : IssueLevel.Warning));
        }

        if (mapped.All(m => m.Level != IssueLevel.Error))
        {
            mapped.Add(new ExtractionIssue(
                CriticField,
                $"[{CriticField}] {verdict.Summary ?? (ZiarnoTexts.Polish
                    ? "Krytyk odrzucił kandydata według rubryki."
                    : "The critic rejected the candidate according to the rubric.")}",
                IssueLevel.Error));
        }

        return new CriticOutcome(CriticStatus.Rejected, mapped, model, cost, null, CostLimited: false);
    }

    private static IReadOnlyList<ExtractionIssue> CombineIssues(
        IReadOnlyList<ExtractionIssue> validatorIssues,
        IReadOnlyList<ExtractionIssue> criticIssues)
    {
        if (criticIssues.Count == 0)
        {
            return validatorIssues;
        }

        if (validatorIssues.Count == 0)
        {
            return criticIssues;
        }

        var combined = new List<ExtractionIssue>(validatorIssues.Count + criticIssues.Count);
        combined.AddRange(validatorIssues);
        combined.AddRange(criticIssues);
        return combined;
    }

    private static IReadOnlyList<ExtractionIssue> ComputeFixedIssues(
        IReadOnlyList<ExtractionIssue> initialIssues,
        IReadOnlyList<ExtractionIssue> finalIssues)
    {
        if (initialIssues.Count == 0)
        {
            return [];
        }

        var remaining = finalIssues
            .Select(i => (i.Field, i.Message, i.Level))
            .ToHashSet();

        return initialIssues
            .Where(i => i.Level == IssueLevel.Error && !remaining.Contains((i.Field, i.Message, i.Level)))
            .ToList();
    }

    private static string BuildRepairPrompt(int repairRoundNumber, IReadOnlyList<ExtractionIssue> issues)
    {
        var sb = new StringBuilder();
        sb.Append((ZiarnoTexts.Polish ? "Runda naprawy #" : "Repair round #")).Append(repairRoundNumber)
            .AppendLine((ZiarnoTexts.Polish
                ? ": wygenerowany obiekt nie przeszedł walidacji. Popraw wszystkie poniższe uwagi i zwróć CAŁY kompletny obiekt JSON zgodny ze schematem (nie pomijaj poprawnych pól):"
                : ": the generated object did not pass validation. Fix all the issues below and return the ENTIRE complete JSON object matching the schema (do not omit correct fields):"));

        foreach (var issue in issues)
        {
            var levelLabel = issue.Level switch
            {
                IssueLevel.Error => (ZiarnoTexts.Polish ? "BŁĄD" : "ERROR"),
                IssueLevel.Warning => (ZiarnoTexts.Polish ? "OSTRZEŻENIE" : "WARNING"),
                _ => "INFO",
            };
            var fieldLabel = string.IsNullOrWhiteSpace(issue.Field) ? "(obiekt)" : issue.Field;
            sb.Append("- [").Append(levelLabel).Append("] ").Append(fieldLabel).Append(": ").AppendLine(issue.Message);
        }

        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// The <see cref="GenerationOptions{T}.MaxCost"/> cap checked before every paid call of the loop: the amount spent plus the estimate of
/// the next call. The estimate is the input from the Ziarno token counter priced for the task's primary model, plus the output (response
/// and reasoning tokens) of the last call in the same role or, without one, of the last call overall. Without a cap it
/// only sums the cost.
/// </summary>
internal sealed class GenerationCostGate(IZiarno ai, decimal? maxCost)
{
    private readonly Dictionary<string, decimal> _lastOutputCost = new(StringComparer.Ordinal);
    private decimal? _lastAnyOutputCost;

    /// <summary>Cost of the calls so far, also of those that ended with an error after the provider had reported usage.</summary>
    public decimal Spent { get; private set; }

    /// <summary>Estimate of the most recently checked call (for diagnostics and tests).</summary>
    public decimal LastEstimate { get; private set; }

    public bool TryAdmit(string task, string role, IList<ChatMessage> messages, ChatOptions? options)
    {
        if (maxCost is not { } limit)
        {
            return true;
        }

        var output = _lastOutputCost.TryGetValue(role, out var sameRole) ? sameRole : _lastAnyOutputCost ?? 0m;
        var estimate = EstimateInputCost(task, messages, options) + output;
        LastEstimate = estimate;

        // When the amount spent equals the cap, only a call without cost and without earlier spending passes (cap 0 with a model without pricing).
        return Spent + estimate <= limit && (Spent < limit || (Spent == 0m && estimate == 0m));
    }

    /// <summary>Adds the cost that the usage records of a call that ended with an error have.</summary>
    public decimal RecordFailed(UsageScope usage)
    {
        var cost = usage.Records.Sum(r => r.Cost ?? 0m);
        Spent += cost;
        return cost;
    }

    /// <summary>
    /// Adds the cost of a response and remembers its output cost for the estimate of the next call in this role. The cost of the response
    /// already has the abandoned attempts of the call (a timeout before the fallback, the loser of a hedged call). When it is not known (one of
    /// them has no price or is still closing), the known part from the usage records counts.
    /// </summary>
    public decimal Record(string task, string role, ChatResponse response, UsageScope usageScope)
    {
        var cost = response.GetCost() ?? usageScope.TotalCost;
        Spent += cost;
        if (maxCost is null)
        {
            return cost;
        }

        var inputCost = 0m;
        if (response.Usage is { InputTokenCount: { } input } usage && Pricing(task, response.GetModelAlias()) is { } pricing)
        {
            var cached = Math.Min(usage.CachedInputTokenCount ?? 0, input);
            inputCost = pricing.Calculate(input, cached, 0, ModelPricing.CacheWriteTokens(usage), ModelPricing.CacheWrite1hTokens(usage));
        }

        var outputCost = Math.Max(0m, cost - inputCost);
        _lastOutputCost[role] = outputCost;
        _lastAnyOutputCost = outputCost;
        return cost;
    }

    private decimal EstimateInputCost(string task, IList<ChatMessage> messages, ChatOptions? options)
    {
        if (Pricing(task, modelAlias: null) is not { } pricing)
        {
            return 0m;
        }

        try
        {
            var tokens = ai.Tokens(task).Estimate(messages, options).Tokens;
            return pricing.Calculate(tokens, 0, 0);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            // An IZiarno implementation without a token counter: estimate only from the output of the previous call.
            return 0m;
        }
    }

    private ModelPricing? Pricing(string task, string? modelAlias)
    {
        try
        {
            var route = ai.Route(task);
            var model = modelAlias is null
                ? null
                : route.Candidates.FirstOrDefault(c => string.Equals(c.ModelAlias, modelAlias, StringComparison.OrdinalIgnoreCase));
            return (model ?? route.Primary).Pricing;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }
}

internal static class GenerationJson
{
    internal static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var opts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            TypeInfoResolver = GenerationJsonContext.Default,
        };
        opts.MakeReadOnly();
        return opts;
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CriticIssue))]
[JsonSerializable(typeof(CriticIssue[]))]
[JsonSerializable(typeof(CriticVerdict))]
internal sealed partial class GenerationJsonContext : JsonSerializerContext;
