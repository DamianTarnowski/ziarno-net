using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ziarno;
using Ziarno.Activities;
using Ziarno.Agents;
using Ziarno.Audit;
using Ziarno.Budgets;
using Ziarno.Providers;
using Ziarno.Tools;
using Ziarno.Tools.Execution;

namespace Ziarno.Agents
{
    /// <summary>
    /// Durable, resumable executor of multi-step agent runs that needs no external workflow engine.
    /// Every model step and every tool call is saved atomically in <see cref="IAgentRunStore"/> under an exclusive lease
    /// with a fencing token, renewed in the background. Before a tool call, a durable start marker is saved and the run and call
    /// identifiers are passed in <see cref="ToolContext.Items"/>. With an <see cref="IToolExecutionJournal"/> attached,
    /// the tool result is replayed after a crash without running the tool again; without a journal, the interrupted step ends
    /// with an error instead of repeating the call.
    /// </summary>
    [Experimental(ZiarnoDiagnostics.DurableRuns)]
    public sealed partial class DurableAgentRunner
    {
        /// <summary>Key in <see cref="ToolContext.Items"/> that holds the durable run identifier (<see cref="AgentRunRecord.RunId"/>).</summary>
        public const string RunIdContextKey = "ziarno.agent_run.run_id";

        /// <summary>Key in <see cref="ToolContext.Items"/> that holds the current tool call identifier (<see cref="AgentRunToolCallSnapshot.CallId"/>).</summary>
        public const string CallIdContextKey = "ziarno.agent_run.call_id";

        /// <summary>Key in <see cref="ToolContext.Items"/> that holds the stable step execution identifier, for the journal and for idempotency in the target system.</summary>
        public const string ExecutionIdContextKey = "ziarno.agent_run.execution_id";

        /// <summary>This many consecutive turns that end with a transient provider error end the run as <see cref="AgentRunStatus.Failed"/>.</summary>
        internal const int MaxConsecutiveProviderFailures = 20;

        // A daily limit passes by itself, so the steps already paid for are not lost. Without a reset time (no credit) waiting does not help.
        private static bool WaitsForQuota(LlmException error) =>
            error is { Kind: LlmErrorKind.QuotaExhausted, QuotaResetAt: not null, ChatRecovery: not ChatRecoveryMode.Stop };

        private const string IsolatedHistoryFingerprintPrefix = "isolated-history-v1:";
        private static readonly TimeSpan JournalResultRetention = TimeSpan.FromDays(7);

        /// <summary>How long a cancellation by the caller waits for the store to save what has already happened.</summary>
        private static readonly TimeSpan SaveTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// How long a run without a cancellation waits for the saving of a step, together with the second attempt and the check of the result. A store
        /// may wait out a restart of its database for a minute in one attempt, so the limit has to be clearly longer than that.
        /// </summary>
        private static readonly TimeSpan SaveWindow = TimeSpan.FromMinutes(2);

        /// <summary>Key in <see cref="Exception.Data"/>: the step of the run with this identifier may still be saved, so the lease stays until it expires.</summary>
        private const string SaveUnknownKey = "ziarno.agent_run.save_unknown";

        private readonly Func<string, IChatClient> _clientFactory;
        private readonly IAgentRunStore _store;
        private readonly Toolbox? _toolbox;
        private readonly IToolAuditSink? _audit;
        private readonly IAiActivityCoordinator? _activityCoordinator;
        private readonly ZiarnoContextVerifier? _contextVerifier;
        private readonly TimeProvider _time;
        private readonly ILogger _logger;
        private readonly IToolExecutionJournal? _toolJournal;
        internal AiAuditEmitter? AuditEvents { private get; init; }
        internal IAiSwitchGate? SwitchGate { private get; init; }
        internal bool RequireVerifiedIdentity { private get; init; }
        internal bool IsolateAgentHistory { private get; init; }
        internal AgentRunAuthorizationCallback? Authority { private get; init; }

        public DurableAgentRunner(
            IZiarno ziarno,
            IAgentRunStore store,
            Toolbox? toolbox = null,
            IToolAuditSink? audit = null,
            IAiActivityCoordinator? activityCoordinator = null,
            ZiarnoContextVerifier? contextVerifier = null,
            TimeProvider? time = null,
            ILogger<DurableAgentRunner>? logger = null,
            IToolExecutionJournal? toolJournal = null)
        {
            ArgumentNullException.ThrowIfNull(ziarno);
            ArgumentNullException.ThrowIfNull(store);
            _clientFactory = ziarno.Chat;
            _store = store;
            _toolbox = toolbox;
            _audit = audit;
            _activityCoordinator = activityCoordinator;
            _contextVerifier = contextVerifier;
            _time = time ?? TimeProvider.System;
            _logger = logger ?? NullLogger<DurableAgentRunner>.Instance;
            _toolJournal = toolJournal;
        }

        public DurableAgentRunner(
            IChatClient chatClient,
            IAgentRunStore store,
            Toolbox? toolbox = null,
            IToolAuditSink? audit = null,
            IAiActivityCoordinator? activityCoordinator = null,
            ZiarnoContextVerifier? contextVerifier = null,
            TimeProvider? time = null,
            ILogger<DurableAgentRunner>? logger = null,
            IToolExecutionJournal? toolJournal = null)
        {
            ArgumentNullException.ThrowIfNull(chatClient);
            ArgumentNullException.ThrowIfNull(store);
            _clientFactory = _ => chatClient;
            _store = store;
            _toolbox = toolbox;
            _audit = audit;
            _activityCoordinator = activityCoordinator;
            _contextVerifier = contextVerifier;
            _time = time ?? TimeProvider.System;
            _logger = logger ?? NullLogger<DurableAgentRunner>.Instance;
            _toolJournal = toolJournal;
        }

        /// <summary>
        /// Creates a new durable run (or idempotently gets the existing one by <see cref="AgentRunRequest.IdempotencyKey"/>)
        /// and executes steps until the run completes, pauses for approval or reaches a limit.
        /// </summary>
        /// <exception cref="LlmException">
        /// A transient provider error (<see cref="LlmException.IsTransient"/>): the completed steps are saved and the run stays in the state
        /// <see cref="AgentRunStatus.Running"/>. The application resumes it after a pause with the same idempotency key or with
        /// <see cref="ResumeAsync"/>; the run identifier is in <c>Data[RunIdContextKey]</c>. A run also waits like this after the provider's
        /// quota is exhausted with a known reset time (<see cref="LlmException.QuotaResetAt"/>); without one (for example no credit) it ends
        /// at once. The twentieth consecutive failed turn ends the run as <see cref="AgentRunStatus.Failed"/>. A failed turn that the provider
        /// charged for goes through the cost limits like an answer: a cost over <see cref="AgentRunLimits.MaxTotalCost"/>, unknown or in another
        /// currency ends the run as <see cref="AgentRunStatus.LimitExceeded"/> instead of this exception.
        /// </exception>
        /// <exception cref="TimeoutException">
        /// With the run identifier in <c>Data[RunIdContextKey]</c>: for two minutes the store did not confirm that the step was saved, so it is unknown
        /// whether it is. The runner repeats nothing on its own and no longer renews the lease. Until the lease expires, a resume returns
        /// <see cref="AgentRunExecutionResult.LeaseContended"/> or the step that was saved late. A resume after that repeats the model turn that has been
        /// paid for if it is still not saved. An error of the store itself after a paid turn, without a cancellation by the caller, means that the turn
        /// is not saved.
        /// </exception>
        public async Task<AgentRunExecutionResult> StartOrResumeAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            request = ValidateRequest(request, requirePrompt: true);
            var runId = Guid.NewGuid().ToString("N");
            var starter = await DemandAccessAsync(new(runId, request.Tenant, request.User, request.Scope, request.TaskName,
                request.WriteMode, AgentRunAccessKind.Start), cancellationToken).ConfigureAwait(false);
            using var starterScope = starter?.Use();
            var initialMessages = BuildInitialMessages(request);
            var now = _time.GetUtcNow().ToUniversalTime();
            var createRequest = new AgentRunCreateRequest(
                RunId: runId,
                Tenant: request.Tenant,
                User: request.User,
                Scope: request.Scope,
                IdempotencyKey: request.IdempotencyKey,
                RequestFingerprint: (IsolateAgentHistory ? IsolatedHistoryFingerprintPrefix : "") + request.ComputeFingerprint(),
                TaskName: request.TaskName,
                DeadlineUtc: now + request.Limits.MaxDuration,
                InitialUntrustedInput: request.UntrustedInput,
                InitialMessages: initialMessages)
            {
                WriteMode = request.WriteMode,
                Limits = request.Limits,
                ActivityOwner = request.ActivityOwner,
                WritePolicyVersion = request.WritePolicyVersion,
                RequiresWritePolicyVerifier = request.WritePolicyVerifierAsync is not null,
                UntrustedInputExemptTools = ToolWritePolicy.ValidateExemptToolsCopy(request.UntrustedInputExemptTools, nameof(request)) is { } exempt ? [.. exempt] : null,
                ToolProtection = AgentRunToolProtection.From(_toolbox),
                FailOnToolException = request.FailOnToolException,
                AuditOrigin = request.AuditOrigin,
            };

            var created = await _store.CreateOrGetAsync(createRequest, cancellationToken).ConfigureAwait(false);
            if (created.FingerprintConflict)
            {
                throw new InvalidOperationException("The idempotency key has already been used for a different agent run request.");
            }
            if (created.CreatedNew && AuditEvents is { Enabled: true } createdEvents)
                await createdEvents.RunAsync(created.Run).ConfigureAwait(false);

            return await RunForCallerAsync(created.Run, request, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Resumes an existing run (for example after a worker restart, an expired lease or an earlier approval).
        /// Refuses to resume when the write mode, limits, activity owner or request parameters differ from the saved ones, when the request adds
        /// an exemption from the write hold, and when the <see cref="Toolbox"/> protects writes less than the one the run was created with.
        /// </summary>
        /// <exception cref="LlmException">A transient provider error; the run still waits to be resumed, as in <see cref="StartOrResumeAsync"/>.</exception>
        /// <exception cref="TimeoutException">It is unknown whether the step is saved, as in <see cref="StartOrResumeAsync"/>.</exception>
        public async Task<AgentRunExecutionResult> ResumeAsync(
            string tenant, string runId, AgentRunRequest contextTemplate, CancellationToken cancellationToken = default)
        {
            AgentRunValidation.ValidateId(tenant, nameof(tenant));
            AgentRunValidation.ValidateId(runId, nameof(runId));
            contextTemplate = ValidateRequest(contextTemplate, requirePrompt: false);
            if (!string.Equals(tenant, contextTemplate.Tenant, StringComparison.Ordinal))
            {
                throw new ArgumentException("The tenant in contextTemplate must match the tenant parameter.", nameof(contextTemplate));
            }

            var run = await _store.GetAsync(tenant, runId, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Agent run '{runId}' was not found for tenant '{tenant}'.");
            return await RunForCallerAsync(run, contextTemplate, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Saves the user's decision in the store, verifies the owner, the consistency of the configuration and the validity of the approval,
        /// and then resumes the run with tools freshly built in <see cref="Toolbox"/>.
        /// </summary>
        /// <exception cref="LlmException">
        /// A transient provider error after the decision was carried out: the decision and the tool result are saved; continue with <see cref="ResumeAsync"/>.
        /// </exception>
        /// <exception cref="TimeoutException">It is unknown whether the step is saved, as in <see cref="StartOrResumeAsync"/>.</exception>
        public async Task<AgentRunExecutionResult> ResolveApprovalAndResumeAsync(
            string tenant,
            string? user,
            string runId,
            AgentRunApprovalDecision decision,
            AgentRunRequest contextTemplate,
            CancellationToken cancellationToken = default)
        {
            AgentRunValidation.ValidateId(tenant, nameof(tenant));
            AgentRunValidation.ValidateOptionalId(user, nameof(user));
            AgentRunValidation.ValidateId(runId, nameof(runId));
            ArgumentNullException.ThrowIfNull(decision);
            contextTemplate = ValidateRequest(contextTemplate, requirePrompt: false);
            if (!string.Equals(tenant, contextTemplate.Tenant, StringComparison.Ordinal))
            {
                throw new ArgumentException("The tenant in contextTemplate must match the tenant parameter.", nameof(contextTemplate));
            }

            // Refuse to resume with a different configuration before the approval decision is saved in the store.
            var precheck = await _store.GetAsync(tenant, runId, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException("The agent run was not found.");
            RequireSameIdentity(precheck, contextTemplate);
            if (!string.Equals(precheck.User, user, StringComparison.Ordinal))
                throw new UnauthorizedAccessException("Only the run owner can record the decision.");
            var actor = await DemandAccessAsync(Access(precheck, AgentRunAccessKind.Approve, precheck.PendingApproval?.ToolName),
                cancellationToken).ConfigureAwait(false);
            using var approvalActor = actor?.Use();
            RequireCompatibleHistory(precheck);
            if (!precheck.IsTerminal)
                ValidateResumeConfiguration(precheck, contextTemplate);

            var approval = await _store.RecordApprovalDecisionAsync(tenant, user, runId, decision, cancellationToken).ConfigureAwait(false);
            switch (approval.Outcome)
            {
                case AgentRunApprovalOutcome.NotFound:
                    throw new KeyNotFoundException($"Agent run '{runId}' was not found for tenant '{tenant}'.");
                case AgentRunApprovalOutcome.UnauthorizedOwner:
                    throw new UnauthorizedAccessException("Only the run owner can approve or reject the tool call.");
                case AgentRunApprovalOutcome.ApprovalMismatch:
                    throw new InvalidOperationException("The approval identifier does not match the pending step of the run.");
                case AgentRunApprovalOutcome.NotWaitingForApproval:
                    throw new InvalidOperationException("The run is not waiting for a tool approval.");
                case AgentRunApprovalOutcome.Expired:
                    if (AuditEvents is { Enabled: true } expiredEvents)
                        await expiredEvents.RunAsync(approval.Run!).ConfigureAwait(false);
                    return await RunForCallerAsync(approval.Run!, contextTemplate, cancellationToken).ConfigureAwait(false);
                case AgentRunApprovalOutcome.AlreadyResolved:
                    if (approval.Run is { PendingApproval.Approved: { } prev } existing && prev == decision.Approved)
                    {
                        return await RunForCallerAsync(existing, contextTemplate, cancellationToken).ConfigureAwait(false);
                    }

                    throw new InvalidOperationException("The tool approval has already been resolved with a different decision.");
                case AgentRunApprovalOutcome.Resolved:
                    ValidateResumeConfiguration(approval.Run!, contextTemplate);
                    if (AuditEvents is { Enabled: true } approvalEvents && approval.Run!.PendingApproval is { } resolved)
                        await approvalEvents.ApprovalAsync(approval.Run, resolved).ConfigureAwait(false);
                    if (approval.Run!.IsTerminal && AuditEvents is { Enabled: true } resolvedEvents)
                        await resolvedEvents.RunAsync(approval.Run).ConfigureAwait(false);
                    return await RunForCallerAsync(approval.Run!, contextTemplate, cancellationToken).ConfigureAwait(false);
                default:
                    throw new InvalidOperationException($"Unknown approval registration outcome: {approval.Outcome}.");
            }
        }

        private async Task<AgentRunExecutionResult> RunForCallerAsync(AgentRunRecord run, AgentRunRequest request, CancellationToken ct)
        {
            RequireSameIdentity(run, request);
            var read = Access(run, AgentRunAccessKind.Read);
            await DemandAccessAsync(read, ct).ConfigureAwait(false);
            RequireCompatibleHistory(run);
            if (run.IsTerminal)
                return new AgentRunExecutionResult(run, ExecutedAnyStep: false);

            ValidateResumeConfiguration(run, request);
            var result = await RunLoopAsync(run, request, ct).ConfigureAwait(false);
            RequireSameIdentity(result.Run, request);
            await DemandAccessAsync(read, ct).ConfigureAwait(false);
            return result;
        }

        private async Task<AgentRunExecutionResult> RunLoopAsync(
            AgentRunRecord initialRun, AgentRunRequest request, CancellationToken cancellationToken)
        {
            var checkNow = _time.GetUtcNow().ToUniversalTime();
            if (initialRun.Status == AgentRunStatus.WaitingForApproval
                && initialRun.PendingApproval is { } waiting
                && checkNow <= waiting.ExpiresAtUtc
                && checkNow <= initialRun.DeadlineUtc)
            {
                return new AgentRunExecutionResult(initialRun, ExecutedAnyStep: false);
            }

            var workerId = string.IsNullOrWhiteSpace(request.WorkerId)
                ? $"worker-{Environment.ProcessId}-{Guid.NewGuid():N}"
                : AgentRunValidation.ValidateId(request.WorkerId, nameof(request.WorkerId));

            var lease = await _store.TryAcquireLeaseAsync(
                initialRun.Tenant, initialRun.RunId, workerId, initialRun.Limits.LeaseDuration, cancellationToken).ConfigureAwait(false);
            if (lease is null)
            {
                var current = await _store.GetAsync(initialRun.Tenant, initialRun.RunId, cancellationToken).ConfigureAwait(false) ?? initialRun;
                var contended = !current.IsTerminal && current.Status != AgentRunStatus.WaitingForApproval;
                return new AgentRunExecutionResult(current, ExecutedAnyStep: false, LeaseContended: contended);
            }

            var run = lease.Run;
            var fence = lease.Fence;
            var executedAny = false;
            var leaseHeld = true;

            // The time limit covers the whole step: the verification and the admission as well as the model call and the tool.
            var untilDeadline = run.DeadlineUtc - _time.GetUtcNow();
            using var deadlineCts = new CancellationTokenSource(untilDeadline > TimeSpan.Zero ? untilDeadline : TimeSpan.Zero, _time);

            using var heartbeatCts = new CancellationTokenSource();
            using var leaseLostCts = new CancellationTokenSource();
            using var admissionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, leaseLostCts.Token, deadlineCts.Token);
            var leaseExpiresTicks = new LeaseExpiryTracker(lease.ExpiresAtUtc);
            var heartbeatTask = StartLeaseHeartbeat(
                run.Tenant, run.RunId, fence, run.Limits.LeaseDuration, leaseExpiresTicks, heartbeatCts.Token, leaseLostCts);

            try
            {
                while (!run.IsTerminal)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (leaseLostCts.IsCancellationRequested)
                    {
                        leaseHeld = false;
                        return await ContendedResultAsync(run, executedAny, cancellationToken).ConfigureAwait(false);
                    }

                    var now = _time.GetUtcNow().ToUniversalTime();
                    var limits = run.Limits;

                    // Expired approval request or run deadline: close the run as LimitExceeded.
                    if (run.Status == AgentRunStatus.WaitingForApproval)
                    {
                        var approvalExpired = run.PendingApproval is { } pending && now > pending.ExpiresAtUtc;
                        var deadlineExpired = now > run.DeadlineUtc;
                        if (approvalExpired || deadlineExpired)
                        {
                            var reason = approvalExpired ? AgentRunLimitReason.ApprovalExpired : AgentRunLimitReason.MaxDuration;
                            var expiredCheckpoint = new AgentRunCheckpoint
                            {
                                ExpectedVersion = run.Version,
                                LeaseFence = fence,
                                NewStatus = AgentRunStatus.LimitExceeded,
                                LimitReason = reason,
                                Step = new AgentRunStepRecord(
                                    0,
                                    AgentRunStepKind.LimitExceeded,
                                    now,
                                    Summary: approvalExpired
                                        ? "The tool approval request has expired."
                                        : "The maximum run duration has elapsed.",
                                    ToolName: run.PendingApproval?.ToolName,
                                    CallId: run.PendingApproval?.CallId,
                                    LimitReason: reason),
                                PendingApproval = null,
                                PendingToolCalls = [],
                                HasUntrustedToolData = run.HasUntrustedToolData,
                                GuardState = run.GuardState,
                                TotalCost = run.TotalCost,
                                Currency = run.Currency,
                                TotalInputTokens = run.TotalInputTokens,
                                TotalOutputTokens = run.TotalOutputTokens,
                                StepsCompleted = run.StepsCompleted,
                            };
                            var expired = await AppendCheckpointAsync(run, expiredCheckpoint, cancellationToken).ConfigureAwait(false);
                            leaseHeld = false;
                            if (expired is null)
                            {
                                var latest = await _store.GetAsync(run.Tenant, run.RunId, cancellationToken).ConfigureAwait(false) ?? run;
                                return new AgentRunExecutionResult(latest, executedAny, LeaseContended: !latest.IsTerminal);
                            }

                            return new AgentRunExecutionResult(expired, ExecutedAnyStep: true);
                        }

                        return new AgentRunExecutionResult(run, executedAny);
                    }

                    // Hard limits before the next step (saved in the run).
                    if (DeadlineReached(run))
                    {
                        var stopped = await CheckpointStopAsync(
                            run, fence, AgentRunStatus.LimitExceeded, AgentRunStepKind.LimitExceeded,
                            AgentRunLimitReason.MaxDuration, "The maximum run duration was exceeded.",
                            "max_duration", null, cancellationToken).ConfigureAwait(false);
                        leaseHeld = false;
                        return stopped ?? await ContendedResultAsync(run, executedAny, cancellationToken).ConfigureAwait(false);
                    }

                    if (run.StepsCompleted >= limits.MaxSteps)
                    {
                        var stopped = await CheckpointStopAsync(
                            run, fence, AgentRunStatus.LimitExceeded, AgentRunStepKind.LimitExceeded,
                            AgentRunLimitReason.MaxSteps, $"The maximum number of steps was reached ({limits.MaxSteps}).",
                            "max_steps", null, cancellationToken).ConfigureAwait(false);
                        leaseHeld = false;
                        return stopped ?? await ContendedResultAsync(run, executedAny, cancellationToken).ConfigureAwait(false);
                    }

                    var limitCurrency = NormalizeCurrency(limits.Currency);
                    var runCurrency = NormalizeCurrency(run.Currency);
                    if (limits.MaxTotalCost is { } budgetLimit)
                    {
                        if (limitCurrency is not null && runCurrency is not null
                            && !string.Equals(runCurrency, limitCurrency, StringComparison.OrdinalIgnoreCase))
                        {
                            var stopped = await CheckpointStopAsync(
                                run, fence, AgentRunStatus.LimitExceeded, AgentRunStepKind.LimitExceeded,
                                AgentRunLimitReason.CurrencyMismatch, "The currency of the run costs so far does not match the limit currency.",
                                "currency_mismatch", null, cancellationToken).ConfigureAwait(false);
                            leaseHeld = false;
                            return stopped ?? await ContendedResultAsync(run, executedAny, cancellationToken).ConfigureAwait(false);
                        }

                        if (run.TotalCost >= budgetLimit)
                        {
                            var stopped = await CheckpointStopAsync(
                                run, fence, AgentRunStatus.LimitExceeded, AgentRunStepKind.LimitExceeded,
                                AgentRunLimitReason.MaxTotalCost, "The maximum cost budget of the run has been used up.",
                                "max_total_cost", null, cancellationToken).ConfigureAwait(false);
                            leaseHeld = false;
                            return stopped ?? await ContendedResultAsync(run, executedAny, cancellationToken).ConfigureAwait(false);
                        }
                    }

                    // Verify the task context (for example a detached user or a blocked tenant).
                    var tool = run.PendingApproval is { Approved: true } approved ? approved.ToolName
                        : run.PendingToolCalls.FirstOrDefault()?.ToolName;
                    var verification = await VerifyContextAsync(run, tool, admissionCts.Token).ConfigureAwait(false);
                    if (!verification.IsVerified)
                    {
                        var reason = AgentRunValidation.Truncate(verification.Refusal.Reason, 512);
                        var stopped = await CheckpointStopAsync(run, fence, AgentRunStatus.LimitExceeded, AgentRunStepKind.LimitExceeded,
                            AgentRunLimitReason.ContextVerificationFailed, reason, verification.Refusal.Code.ToString(), reason,
                            cancellationToken).ConfigureAwait(false);
                        leaseHeld = false;
                        return stopped ?? await ContendedResultAsync(run, executedAny, cancellationToken).ConfigureAwait(false);
                    }

                    var verifiedContext = verification.Context;
                    using var actorScope = verification.Actor?.Use();
                    var switchTarget = SwitchGate is null ? null : AiSwitchScope.ForAgentStep(verifiedContext, run.TaskName);
                    await using var stepPermission = SwitchGate is { } gate && switchTarget is not null
                        ? await gate.TryEnterAsync(switchTarget, admissionCts.Token).ConfigureAwait(false) : null;
                    if (SwitchGate is not null && stepPermission is null)
                        return new AgentRunExecutionResult(run, executedAny) { AiSwitchPaused = true };

                    // AI activity coordinator (data erasure barrier / account cut-off) with the persisted owner.
                    AiActivity? activity = null;
                    if (_activityCoordinator is not null && run.ActivityOwner is { } owner)
                    {
                        var admission = await _activityCoordinator.TryBeginAsync(owner, admissionCts.Token).ConfigureAwait(false);
                        if (admission is AiActivityAdmission.Refused refused)
                        {
                            var stopped = await CheckpointStopAsync(
                                run, fence, AgentRunStatus.Cancelled, AgentRunStepKind.Cancelled,
                                AgentRunLimitReason.ActivityRefused,
                                AgentRunValidation.Truncate(refused.Reason, 512),
                                "activity_refused",
                                AgentRunValidation.Truncate(refused.Reason, 512),
                                cancellationToken).ConfigureAwait(false);
                            leaseHeld = false;
                            return stopped ?? await ContendedResultAsync(run, executedAny, cancellationToken).ConfigureAwait(false);
                        }

                        activity = ((AiActivityAdmission.Accepted)admission).Activity;
                    }

                    await using (activity)
                    {
                        using var activityScope = activity?.Use();
                        using var contextScope = verifiedContext.Use();
                        using var switchOperation = switchTarget is not null
                            && (!IsolateAgentHistory || AiOperationScope.Current?.Name != switchTarget.Function)
                            ? AiOperationScope.Begin(switchTarget.Function!, run.RunId) : null;
                        using var switchScope = switchTarget?.Use();
                        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                            admissionCts.Token, activity?.CancellationToken ?? CancellationToken.None);
                        var stepCt = linkedCts.Token;

                        // STEP 1: Resolved write approval.
                        if (run.PendingApproval is { Approved: not null } resolvedApproval)
                        {
                            var stepOutcome = await ExecuteResolvedApprovalAsync(
                                run, fence, resolvedApproval, request, activity, leaseExpiresTicks, leaseLostCts, stepCt, cancellationToken).ConfigureAwait(false);
                            if (stepOutcome.LeaseLost)
                            {
                                leaseHeld = false;
                                return await ContendedResultAsync(run, executedAny, cancellationToken).ConfigureAwait(false);
                            }

                            run = stepOutcome.Run!;
                            if (run.LeaseUntilUtc is { } ext1) leaseExpiresTicks.Update(ext1);
                            executedAny = true;
                            if (run.IsTerminal || run.Status != AgentRunStatus.Running)
                            {
                                leaseHeld = false;
                                return new AgentRunExecutionResult(run, executedAny);
                            }

                            continue;
                        }

                        // STEP 2: Pending tool calls from the previous model turn.
                        if (run.PendingToolCalls.Count > 0)
                        {
                            var stepOutcome = await ExecuteNextPendingToolAsync(
                                run, fence, request, activity, leaseExpiresTicks, leaseLostCts, stepCt, cancellationToken).ConfigureAwait(false);
                            if (stepOutcome.LeaseLost)
                            {
                                leaseHeld = false;
                                return await ContendedResultAsync(run, executedAny, cancellationToken).ConfigureAwait(false);
                            }

                            run = stepOutcome.Run!;
                            if (run.LeaseUntilUtc is { } ext2) leaseExpiresTicks.Update(ext2);
                            executedAny = true;
                            if (run.IsTerminal || run.Status != AgentRunStatus.Running)
                            {
                                leaseHeld = false;
                                return new AgentRunExecutionResult(run, executedAny);
                            }

                            continue;
                        }

                        // STEP 3: A single LLM turn (tool declarations only).
                        var turnOutcome = await ExecuteModelTurnAsync(
                            run, fence, request, activity, leaseLostCts, stepCt, cancellationToken).ConfigureAwait(false);
                        if (turnOutcome.LeaseLost)
                        {
                            leaseHeld = false;
                            return await ContendedResultAsync(run, executedAny, cancellationToken).ConfigureAwait(false);
                        }

                        run = turnOutcome.Run!;
                        if (turnOutcome.SwitchPaused)
                        {
                            return new AgentRunExecutionResult(run, executedAny) { AiSwitchPaused = true };
                        }

                        if (run.LeaseUntilUtc is { } ext3) leaseExpiresTicks.Update(ext3);
                        executedAny = true;
                        if (run.IsTerminal || run.Status != AgentRunStatus.Running)
                        {
                            leaseHeld = false;
                            return new AgentRunExecutionResult(run, executedAny);
                        }
                    }
                }

                leaseHeld = false;
                return new AgentRunExecutionResult(run, executedAny);
            }
            catch (Exception ex) when (IsSaveUnknown(ex, run))
            {
                // The saving may still arrive, and the store accepts it only under this lease. Without the lease, somebody could pay for the same turn again at once.
                ex.Data[RunIdContextKey] = run.RunId;   // also in a cancellation or an error of the journal, which come out as they are
                leaseHeld = false;
                throw;
            }
            catch (OperationCanceledException) when (admissionCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // The verification or the admission of a step was interrupted; a step in progress handles its own interruption.
                var stopped = leaseLostCts.IsCancellationRequested ? null : await CheckpointStopAsync(
                    run, fence, AgentRunStatus.LimitExceeded, AgentRunStepKind.LimitExceeded, AgentRunLimitReason.MaxDuration,
                    "The maximum run duration was exceeded before the step started.", "max_duration", null, cancellationToken).ConfigureAwait(false);
                leaseHeld = false;
                return stopped ?? await ContendedResultAsync(run, executedAny, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                heartbeatCts.Cancel();
                using var cleanupCts = new CancellationTokenSource(SaveTimeout, _time);   // a store that hangs must not hold the caller; the lease expires by itself
                try
                {
                    await WithinAsync(heartbeatTask, cleanupCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    LogLeaseRenewFailed(_logger, run.RunId, run.Tenant, LoggedException.From(ex));
                }

                // Release the lease on every exit without a terminal state (also for an expired WaitingForApproval).
                if (leaseHeld && !run.IsTerminal)
                {
                    try
                    {
                        await WithinAsync(_store.ReleaseLeaseAsync(run.Tenant, run.RunId, fence, cleanupCts.Token), cleanupCts.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        LogLeaseReleaseFailed(_logger, run.RunId, run.Tenant, LoggedException.From(ex));
                    }
                }
            }
        }

        private Task StartLeaseHeartbeat(
            string tenant,
            string runId,
            Guid fence,
            TimeSpan leaseDuration,
            LeaseExpiryTracker expiryTracker,
            CancellationToken stopCt,
            CancellationTokenSource leaseLostCts)
        {
            var intervalTicks = Math.Clamp(
                leaseDuration.Ticks / 3,
                TimeSpan.FromMilliseconds(100).Ticks,
                TimeSpan.FromSeconds(30).Ticks);
            var interval = TimeSpan.FromTicks(intervalTicks);

            if (ExecutionContext.IsFlowSuppressed())
            {
                return Task.Run(() => RunLeaseHeartbeatAsync(tenant, runId, fence, leaseDuration, interval, expiryTracker, stopCt, leaseLostCts), CancellationToken.None);
            }

            using (ExecutionContext.SuppressFlow())
            {
                return Task.Run(() => RunLeaseHeartbeatAsync(tenant, runId, fence, leaseDuration, interval, expiryTracker, stopCt, leaseLostCts), CancellationToken.None);
            }
        }

        private async Task RunLeaseHeartbeatAsync(
            string tenant,
            string runId,
            Guid fence,
            TimeSpan leaseDuration,
            TimeSpan interval,
            LeaseExpiryTracker expiryTracker,
            CancellationToken stopCt,
            CancellationTokenSource leaseLostCts)
        {
            using var timer = new PeriodicTimer(interval, _time);
            try
            {
                while (await timer.WaitForNextTickAsync(stopCt).ConfigureAwait(false))
                {
                    try
                    {
                        var renewedUntil = await _store.TryRenewLeaseAsync(tenant, runId, fence, leaseDuration, stopCt).ConfigureAwait(false);
                        if (renewedUntil is { } nextUntil)
                        {
                            expiryTracker.Update(nextUntil);
                        }
                        else
                        {
                            TryCancelLeaseLost(leaseLostCts);
                            return;
                        }
                    }
                    catch (OperationCanceledException) when (stopCt.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        LogLeaseRenewFailed(_logger, runId, tenant, LoggedException.From(ex));
                        if (_time.GetUtcNow().ToUniversalTime() >= expiryTracker.GetUtc())
                        {
                            TryCancelLeaseLost(leaseLostCts);
                            return;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (stopCt.IsCancellationRequested)
            {
            }
        }

        private static void TryCancelLeaseLost(CancellationTokenSource cts)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private async Task<StepResult> ExecuteResolvedApprovalAsync(
            AgentRunRecord run,
            Guid fence,
            AgentRunApproval approval,
            AgentRunRequest request,
            AiActivity? activity,
            LeaseExpiryTracker leaseExpires,
            CancellationTokenSource leaseLostCts,
            CancellationToken stepCt,
            CancellationToken callerCt)
        {
            var now = _time.GetUtcNow().ToUniversalTime();
            string resultText;
            bool isError;
            bool touchedUntrusted = false;
            var guardState = run.GuardState;

            if (approval.Approved != true)
            {
                resultText = string.IsNullOrWhiteSpace(approval.DecisionReason)
                    ? (ZiarnoTexts.Polish
                        ? $"Użytkownik odrzucił wykonanie narzędzia „{approval.ToolName}”."
                        : $"The user rejected the execution of tool '{approval.ToolName}'.")
                    : (ZiarnoTexts.Polish
                        ? $"Użytkownik odrzucił wykonanie narzędzia „{approval.ToolName}”: {approval.DecisionReason}"
                        : $"The user rejected the execution of tool '{approval.ToolName}': {approval.DecisionReason}");
                isError = true;
            }
            else
            {
                // Fresh permissions after the approval are verified here in every mode: an approved write goes through Toolbox as in Suggest.
                bool policyAllowed;
                try
                {
                    policyAllowed = (_toolbox?.TryGetToolMetadata(approval.ToolName, out var writes, out _) == true && !writes)
                        || await VerifyApprovedWritePolicyAsync(run, request, stepCt).ConfigureAwait(false);
                    stepCt.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) when (leaseLostCts.IsCancellationRequested && !callerCt.IsCancellationRequested)
                {
                    return StepResult.Lost();
                }
                catch (OperationCanceledException) when (stepCt.IsCancellationRequested && !callerCt.IsCancellationRequested)
                {
                    return await StopInterruptedAsync(run, fence, activity, "write policy verification", callerCt).ConfigureAwait(false);
                }

                var callSnapshot = new AgentRunToolCallSnapshot(approval.CallId, approval.ToolName, approval.ArgumentsJson);
                var executionId = ToolExecutionId(run, approval.CallId);
                var (authorizedTools, state) = policyAllowed
                    ? BuildAuthorizedTools(run, request, callSnapshot, executionId, approvedByHuman: true)
                    : ([], CreateSeededState(run));
                var tool = FindAuthorizedFunction(authorizedTools, approval.ToolName);
                if (!policyAllowed || tool is null)
                {
                    if (await StopIfStartedAsync(run, fence, approval.CallId, approval.ToolName, callerCt).ConfigureAwait(false) is { } interrupted)
                    {
                        return interrupted;
                    }

                    resultText = (ZiarnoTexts.Polish
                        ? $"Odmowa wykonania narzędzia „{approval.ToolName}”: uprawnienia zapisu zostały wycofane lub narzędzie nie jest już dostępne."
                        : $"Execution of tool '{approval.ToolName}' was refused: write permissions were revoked or the tool is no longer available.");
                    isError = true;
                }
                else
                {
                    var executed = await ExecuteToolWithGuardAsync(
                        run, fence, tool, callSnapshot, executionId, isApprovedWrite: true, state, request, activity, leaseExpires, leaseLostCts, stepCt, callerCt).ConfigureAwait(false);
                    if (executed.TerminalResult is not null)
                    {
                        return executed.TerminalResult.Value;
                    }

                    run = executed.Run;
                    resultText = executed.Outcome.ResultText;
                    isError = executed.Outcome.IsError;
                    touchedUntrusted = executed.Outcome.TouchedUntrusted;
                    guardState = AgentRunGuardState.Merge(run.GuardState, executed.GuardState);
                }
            }

            var toolMsg = new AgentRunMessageSnapshot(
                "tool",
                ToolResults: [new AgentRunToolResultSnapshot(approval.CallId, resultText, isError)]);

            var checkpoint = new AgentRunCheckpoint
            {
                ExpectedVersion = run.Version,
                LeaseFence = fence,
                NewStatus = AgentRunStatus.Running,
                Step = new AgentRunStepRecord(
                    0,
                    AgentRunStepKind.ToolCall,
                    now,
                    Summary: approval.Approved == true
                        ? (isError ? "The approved tool returned an error or a refusal." : "The approved write tool was executed.")
                        : "The write tool call was rejected.",
                    ToolName: approval.ToolName,
                    CallId: approval.CallId),
                AppendMessages = [toolMsg],
                PendingApproval = null,
                PendingToolCalls = run.PendingToolCalls,
                HasUntrustedToolData = run.HasUntrustedToolData || touchedUntrusted,
                GuardState = guardState,
                TotalCost = run.TotalCost,
                Currency = run.Currency,
                TotalInputTokens = run.TotalInputTokens,
                TotalOutputTokens = run.TotalOutputTokens,
                StepsCompleted = run.StepsCompleted + 1,
                ExtendLeaseUntilUtc = _time.GetUtcNow().ToUniversalTime() + run.Limits.LeaseDuration,
            };

            var updated = await AppendCheckpointAsync(run, checkpoint, callerCt).ConfigureAwait(false);
            return updated is null ? StepResult.Lost() : StepResult.Ok(updated);
        }

        private async Task<StepResult> ExecuteNextPendingToolAsync(
            AgentRunRecord run,
            Guid fence,
            AgentRunRequest request,
            AiActivity? activity,
            LeaseExpiryTracker leaseExpires,
            CancellationTokenSource leaseLostCts,
            CancellationToken stepCt,
            CancellationToken callerCt)
        {
            var next = run.PendingToolCalls[0];
            var remaining = run.PendingToolCalls.Count > 1
                ? run.PendingToolCalls.Skip(1).ToArray()
                : Array.Empty<AgentRunToolCallSnapshot>();
            var now = _time.GetUtcNow().ToUniversalTime();

            if (next.InvalidArguments)
            {
                return await RefusePendingCallAsync(run, fence, next, remaining,
                    ToolLoopChatClient.InvalidArgumentsNotice, "A call with invalid JSON arguments was rejected.", callerCt).ConfigureAwait(false);
            }

            var executionId = ToolExecutionId(run, next.CallId);
            var (authorizedTools, state) = BuildAuthorizedTools(run, request, next, executionId);
            var tool = FindAuthorizedFunction(authorizedTools, next.ToolName);

            // An approval request also saves a checkpoint and would clear the marker, for example when the tool got the approval requirement only after the crash.
            if ((tool is null || tool.GetService<ApprovalRequiredAIFunction>() is not null)
                && await StopIfStartedAsync(run, fence, next.CallId, next.ToolName, callerCt).ConfigureAwait(false) is { } interrupted)
            {
                return interrupted;
            }

            if (tool is null)
            {
                return await RefusePendingCallAsync(run, fence, next, remaining,
                    ZiarnoTexts.Polish
                        ? $"Błąd: narzędzie „{next.ToolName}” nie jest dostępne w bieżącym kontekście."
                        : $"Error: tool '{next.ToolName}' is not available in the current context.",
                    "The tool is not available in the current context.", callerCt).ConfigureAwait(false);
            }

            // A write in Suggest mode, or a tool with its own approval requirement, which Toolbox hides under its wrapper in the other
            // modes -> pause the run for user approval, do NOT execute!
            if (tool.GetService<ApprovalRequiredAIFunction>() is not null)
            {
                if (ArgumentRefusal(run, tool, next, beforeApproval: true) is { } refusal)
                {
                    return await RefusePendingCallAsync(run, fence, next, remaining,
                        refusal, "A call with arguments that the tool does not accept was rejected.", callerCt).ConfigureAwait(false);
                }

                var requestedExpires = now + run.Limits.ApprovalTimeout;
                var effectiveExpires = requestedExpires <= run.DeadlineUtc ? requestedExpires : run.DeadlineUtc;
                var approval = new AgentRunApproval(
                    ApprovalId: Guid.NewGuid().ToString("N"),
                    CallId: next.CallId,
                    ToolName: next.ToolName,
                    ArgumentsJson: next.ArgumentsJson,
                    RequestedAtUtc: now,
                    ExpiresAtUtc: effectiveExpires);
                var pauseCheckpoint = new AgentRunCheckpoint
                {
                    ExpectedVersion = run.Version,
                    LeaseFence = fence,
                    NewStatus = AgentRunStatus.WaitingForApproval,
                    Step = new AgentRunStepRecord(
                        0,
                        AgentRunStepKind.ApprovalRequested,
                        now,
                        Summary: "The run is paused, waiting for approval of a write tool.",
                        ToolName: next.ToolName,
                        CallId: next.CallId),
                    PendingApproval = approval,
                    PendingToolCalls = remaining,
                    HasUntrustedToolData = run.HasUntrustedToolData,
                    GuardState = run.GuardState,
                    TotalCost = run.TotalCost,
                    Currency = run.Currency,
                    TotalInputTokens = run.TotalInputTokens,
                    TotalOutputTokens = run.TotalOutputTokens,
                    StepsCompleted = run.StepsCompleted,
                };
                var paused = await AppendCheckpointAsync(run, pauseCheckpoint, callerCt).ConfigureAwait(false);
                return paused is null ? StepResult.Lost() : StepResult.Ok(paused);
            }

            var executed = await ExecuteToolWithGuardAsync(
                run, fence, tool, next, executionId, isApprovedWrite: false, state, request, activity, leaseExpires, leaseLostCts, stepCt, callerCt).ConfigureAwait(false);
            if (executed.TerminalResult is not null)
            {
                return executed.TerminalResult.Value;
            }

            run = executed.Run;
            var toolMessage = new AgentRunMessageSnapshot(
                "tool",
                ToolResults: [new AgentRunToolResultSnapshot(next.CallId, executed.Outcome.ResultText, executed.Outcome.IsError)]);
            var doneCheckpoint = new AgentRunCheckpoint
            {
                ExpectedVersion = run.Version,
                LeaseFence = fence,
                NewStatus = AgentRunStatus.Running,
                Step = new AgentRunStepRecord(
                    0,
                    AgentRunStepKind.ToolCall,
                    _time.GetUtcNow().ToUniversalTime(),
                    Summary: executed.Outcome.IsError ? "The tool ended with an error." : "The tool was executed.",
                    ToolName: next.ToolName,
                    CallId: next.CallId),
                AppendMessages = [toolMessage],
                PendingApproval = null,
                PendingToolCalls = remaining,
                HasUntrustedToolData = run.HasUntrustedToolData || executed.Outcome.TouchedUntrusted,
                GuardState = AgentRunGuardState.Merge(run.GuardState, executed.GuardState),
                TotalCost = run.TotalCost,
                Currency = run.Currency,
                TotalInputTokens = run.TotalInputTokens,
                TotalOutputTokens = run.TotalOutputTokens,
                StepsCompleted = run.StepsCompleted + 1,
                ExtendLeaseUntilUtc = _time.GetUtcNow().ToUniversalTime() + run.Limits.LeaseDuration,
            };
            var updated = await AppendCheckpointAsync(run, doneCheckpoint, callerCt).ConfigureAwait(false);
            return updated is null ? StepResult.Lost() : StepResult.Ok(updated);
        }

        /// <summary>The tool does not start; the model gets the reason and the run goes on.</summary>
        private async Task<StepResult> RefusePendingCallAsync(
            AgentRunRecord run,
            Guid fence,
            AgentRunToolCallSnapshot call,
            IReadOnlyList<AgentRunToolCallSnapshot> remaining,
            string reason,
            string summary,
            CancellationToken callerCt)
        {
            var now = _time.GetUtcNow().ToUniversalTime();
            var checkpoint = new AgentRunCheckpoint
            {
                ExpectedVersion = run.Version,
                LeaseFence = fence,
                NewStatus = AgentRunStatus.Running,
                Step = new AgentRunStepRecord(
                    0,
                    AgentRunStepKind.ToolCall,
                    now,
                    Summary: summary,
                    ToolName: call.ToolName,
                    CallId: call.CallId),
                AppendMessages = [new AgentRunMessageSnapshot("tool", ToolResults: [new AgentRunToolResultSnapshot(call.CallId, reason, IsError: true)])],
                PendingApproval = null,
                PendingToolCalls = remaining,
                HasUntrustedToolData = run.HasUntrustedToolData,
                GuardState = run.GuardState,
                TotalCost = run.TotalCost,
                Currency = run.Currency,
                TotalInputTokens = run.TotalInputTokens,
                TotalOutputTokens = run.TotalOutputTokens,
                StepsCompleted = run.StepsCompleted + 1,
                ExtendLeaseUntilUtc = now + run.Limits.LeaseDuration,
            };
            var updated = await AppendCheckpointAsync(run, checkpoint, callerCt).ConfigureAwait(false);
            return updated is null ? StepResult.Lost() : StepResult.Ok(updated);
        }

        /// <summary>
        /// The previous worker started this call and now it can be neither resumed nor replayed (missing tool, revoked permission):
        /// the result is unknown, so the run ends with an error instead of telling the model that nothing was executed.
        /// </summary>
        private async Task<StepResult?> StopIfStartedAsync(AgentRunRecord run, Guid fence, string callId, string toolName, CancellationToken ct)
        {
            if (run.ActiveToolCall is not { } started || !string.Equals(started.CallId, callId, StringComparison.Ordinal))
            {
                return null;
            }

            var uncertain = await CheckpointStopRecordAsync(
                run, fence, AgentRunStatus.Failed, AgentRunStepKind.Failed, AgentRunLimitReason.None,
                $"The previous worker started tool '{toolName}' and now it cannot be resumed - the result is unknown, stopped without running it again.",
                "ToolExecutionUncertain", null, ct).ConfigureAwait(false);
            return uncertain is null ? StepResult.Lost() : StepResult.Ok(uncertain);
        }

        /// <summary>
        /// Removes the start mark of a call that this worker did not start. The call and its approval stay, so a resumed run starts it again.
        /// If the journal wrote an entry despite the error, the journal decides then. When the store has not answered, <paramref name="leaving"/>, the
        /// exception on its way to the caller, says so: a late removal is accepted only under the same lease.
        /// </summary>
        private async Task UnmarkToolCallAsync(AgentRunRecord run, Guid fence, AgentRunToolCallSnapshot call, Exception? leaving, CancellationToken callerCt,
            string? unconfirmedExecution = null, bool lostLease = false)
        {
            try
            {
                var checkpoint = new AgentRunCheckpoint
                {
                    ExpectedVersion = run.Version,
                    LeaseFence = fence,
                    NewStatus = AgentRunStatus.Running,
                    Step = new AgentRunStepRecord(
                        0,
                        AgentRunStepKind.ToolCall,
                        _time.GetUtcNow().ToUniversalTime(),
                        Summary: "The tool did not start. Its call remains pending until the run resumes.",
                        ToolName: call.ToolName,
                        CallId: call.CallId),
                    PendingApproval = run.PendingApproval,
                    PendingToolCalls = run.PendingToolCalls,
                    HasUntrustedToolData = run.HasUntrustedToolData,
                    GuardState = run.GuardState,
                    TotalCost = run.TotalCost,
                    Currency = run.Currency,
                    TotalInputTokens = run.TotalInputTokens,
                    TotalOutputTokens = run.TotalOutputTokens,
                    StepsCompleted = run.StepsCompleted,
                };
                if (lostLease)
                {
                    await ClearUnusedMarkerAsync(run, checkpoint).ConfigureAwait(false);
                    return;
                }

                if (unconfirmedExecution is null)
                {
                    await AppendCheckpointAsync(run, checkpoint, callerCt).ConfigureAwait(false);
                    return;
                }

                // Advance the expected version to reject a marker still in transit. If it was saved first,
                // remove only our marker under the same lease. This worker has not invoked the tool.
                using var limit = new CancellationTokenSource(SaveTimeout, _time);
                if (await WithinAsync(SaveCheckpointAsync(run, checkpoint, limit.Token), limit.Token).ConfigureAwait(false) is not null)
                    return;
                var stored = await WithinAsync(_store.GetAsync(run.Tenant, run.RunId, limit.Token), limit.Token).ConfigureAwait(false);
                if (stored is { ActiveToolCall: { } marker, Status: AgentRunStatus.Running }
                    && stored.Version == run.Version + 1 && marker.ExecutionId == unconfirmedExecution
                    && marker.CallId == call.CallId && marker.ToolName == call.ToolName && marker.ArgumentsJson == call.ArgumentsJson)
                {
                    if (stored.LeaseFence == fence && await WithinAsync(
                        SaveCheckpointAsync(stored, checkpoint with { ExpectedVersion = stored.Version }, limit.Token),
                        limit.Token).ConfigureAwait(false) is not null) return;

                    // The reply may have been lost for longer than the lease, without anyone taking over the step.
                    if (stored.LeaseFence == fence || stored.LeaseFence == Guid.Empty)
                        await ClearUnusedMarkerAsync(stored, checkpoint).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogJournalFinalizeFailed(_logger, run.RunId, run.Tenant, call.ToolName, LoggedException.From(ex));
                if (leaving is not null && (IsSaveUnknown(ex, run) || ex is TimeoutException or OperationCanceledException))
                    leaving.Data[SaveUnknownKey] = run.RunId;
            }
        }

        /// <summary>The deadline by the configured clock: its timer can be late, and a caller's callback can ignore the cancellation.</summary>
        private bool DeadlineReached(AgentRunRecord run) => _time.GetUtcNow() >= run.DeadlineUtc;

        // This worker did not invoke the tool. A fresh, short lease may clear its marker only if
        // no worker has taken the run in the meantime. Each acquisition increments the version.
        private async Task ClearUnusedMarkerAsync(AgentRunRecord run, AgentRunCheckpoint checkpoint)
        {
            using var limit = new CancellationTokenSource(SaveTimeout, _time);
            var lease = await WithinAsync(_store.TryAcquireLeaseAsync(run.Tenant, run.RunId, $"cleanup-{Guid.NewGuid():N}",
                SaveTimeout, limit.Token), limit.Token).ConfigureAwait(false);
            if (lease is null) return;

            var release = true;
            try
            {
                var current = lease.Run;
                if (current.Status != AgentRunStatus.Running || current.Version != run.Version + 1
                    || current.LeaseFence != lease.Fence || current.ActiveToolCall is not { } marker
                    || run.ActiveToolCall is not { } original || marker.ExecutionId != original.ExecutionId
                    || marker.CallId != original.CallId || marker.ToolName != original.ToolName
                    || marker.ArgumentsJson != original.ArgumentsJson || marker.IsApprovedWrite != original.IsApprovedWrite) return;

                // A late save still needs this lease. If the reply is lost, the lease expires on its own after ten seconds.
                release = false;
                await WithinAsync(SaveCheckpointAsync(current, checkpoint with
                {
                    ExpectedVersion = current.Version,
                    LeaseFence = lease.Fence,
                }, limit.Token), limit.Token).ConfigureAwait(false);
                release = true;
            }
            finally
            {
                if (release)
                {
                    using var finish = new CancellationTokenSource(SaveTimeout, _time);
                    await WithinAsync(_store.ReleaseLeaseAsync(run.Tenant, run.RunId, lease.Fence, finish.Token), finish.Token).ConfigureAwait(false);
                }
            }
        }

        /// <summary>Closes a run whose step was interrupted by an activity cutoff or, when the activity goes on, by the run deadline.</summary>
        private async Task<StepResult> StopInterruptedAsync(
            AgentRunRecord run, Guid fence, AiActivity? activity, string during, CancellationToken callerCt, TurnSpending spent = default)
        {
            var stopped = activity?.CancellationToken.IsCancellationRequested == true
                ? await CheckpointStopRecordAsync(
                    run, fence, AgentRunStatus.Cancelled, AgentRunStepKind.Cancelled, AgentRunLimitReason.ActivityRefused,
                    $"The activity was cut off during {during}.", StopCode(run, "activity_cancelled"), null, callerCt, spent).ConfigureAwait(false)
                : await CheckpointStopRecordAsync(
                    run, fence, AgentRunStatus.LimitExceeded, AgentRunStepKind.LimitExceeded, AgentRunLimitReason.MaxDuration,
                    $"The maximum run duration was exceeded during {during}.", StopCode(run, "max_duration"), null, callerCt, spent).ConfigureAwait(false);
            return stopped is null ? StepResult.Lost() : StepResult.Ok(stopped);
        }

        /// <summary>The checkpoint clears the start marker, so a write that started and has no saved result must stay visible in the error code.</summary>
        private string? StopCode(AgentRunRecord run, string? code) =>
            run.ActiveToolCall is { } started && !(_toolbox?.TryGetToolMetadata(started.ToolName, out var writes, out _) == true && !writes)
                ? "ToolExecutionUncertain"
                : code;

        private async Task<GuardedToolExecution> ExecuteToolWithGuardAsync(
            AgentRunRecord run,
            Guid fence,
            AIFunction tool,
            AgentRunToolCallSnapshot call,
            string executionId,
            bool isApprovedWrite,
            InjectionState state,
            AgentRunRequest request,
            AiActivity? activity,
            LeaseExpiryTracker leaseExpires,
            CancellationTokenSource leaseLostCts,
            CancellationToken stepCt,
            CancellationToken callerCt)
        {
            using var auditRun = AuditEvents is { Enabled: true } events ? events.UseRun(run) : null;
            if (AiPseudonymizationSession.HasUnrestoredValue(call.ArgumentsJson))
            {
                var invalid = await CheckpointStopRecordAsync(
                    run, fence, AgentRunStatus.Failed, AgentRunStepKind.Failed, AgentRunLimitReason.None,
                    "Unresolved placeholder in the tool arguments.", "UnrestoredToolArgument", null, callerCt).ConfigureAwait(false);
                return GuardedToolExecution.Stop(run, invalid is null ? StepResult.Lost() : StepResult.Ok(invalid));
            }
            if (DeadlineReached(run))
            {
                return GuardedToolExecution.Stop(run, await StopInterruptedAsync(run, fence, null, "the preparation of a tool", callerCt).ConfigureAwait(false));
            }

            var wasAlreadyActive = false;
            AgentRunActiveToolCall activeCall;
            if (run.ActiveToolCall is { } existingActive)
            {
                if (!string.Equals(existingActive.CallId, call.CallId, StringComparison.Ordinal)
                    || !string.Equals(existingActive.ToolName, call.ToolName, StringComparison.Ordinal)
                    || existingActive.IsApprovedWrite != isApprovedWrite)
                {
                    var mismatch = await CheckpointStopRecordAsync(
                        run, fence, AgentRunStatus.Failed, AgentRunStepKind.Failed,
                        AgentRunLimitReason.None,
                        $"Inconsistent started-tool-call marker ('{existingActive.ToolName}' instead of '{call.ToolName}').",
                        "ToolExecutionUncertain", null, callerCt).ConfigureAwait(false);
                    return GuardedToolExecution.Stop(run, mismatch is null ? StepResult.Lost() : StepResult.Ok(mismatch));
                }

                wasAlreadyActive = true;
                activeCall = existingActive;
            }
            else
            {
                // Only before the marker: a started call may have run already, so its journal decides about it and not the arguments.
                if (ArgumentRefusal(run, tool, call) is { } refusal)
                {
                    return new GuardedToolExecution(run, new ToolInvokeOutcome(refusal, IsError: true, TouchedUntrusted: false, null), null, null);
                }

                var extendUntil = _time.GetUtcNow().ToUniversalTime() + run.Limits.LeaseDuration;
                activeCall = new AgentRunActiveToolCall(
                    call.CallId, call.ToolName, call.ArgumentsJson, executionId, _time.GetUtcNow().ToUniversalTime(), isApprovedWrite);
                var marked = await MarkToolCallStartedAsync(run, fence, activeCall, extendUntil, callerCt).ConfigureAwait(false);
                if (marked is null)
                {
                    return GuardedToolExecution.Stop(run, StepResult.Lost());
                }

                run = marked;
                if (run.LeaseUntilUtc is { } renewed) leaseExpires.Update(renewed);
            }

            var isSelfJournaled = tool.GetService(typeof(JournaledAIFunction)) is not null;
            if (_toolJournal is not null && !isSelfJournaled)
            {
                var journalToolName = call.ToolName.Length <= 64
                    ? call.ToolName
                    : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(call.ToolName)));
                var journalRequest = new ToolExecutionRequest(
                    run.Tenant,
                    activeCall.ExecutionId,
                    run.User,
                    journalToolName,
                    "agent-run:1",
                    ComputeArgumentsHash(call.ArgumentsJson),
                    JournalResultRetention)
                {
                    AiOperation = AiOperationScope.Current,
                };

                ToolExecutionClaim? claim;
                try
                {
                    claim = wasAlreadyActive
                        ? await JournaledAIFunction.ClaimStartedAsync(_toolJournal, journalRequest, run.Limits.LeaseDuration, stepCt, _time).ConfigureAwait(false)
                        : await JournaledAIFunction.ClaimNewAsync(_toolJournal, journalRequest, run.Limits.LeaseDuration, stepCt, _time).ConfigureAwait(false);
                    if (!wasAlreadyActive && claim is { Action: ToolExecutionAction.Blocked, BlockReason: ToolExecutionErrorKind.InProgress })
                    {
                        throw new ToolExecutionException(ToolExecutionErrorKind.InProgress);
                    }
                }
                catch (OperationCanceledException) when (leaseLostCts.IsCancellationRequested && !callerCt.IsCancellationRequested)
                {
                    if (!wasAlreadyActive) await UnmarkToolCallAsync(run, fence, call, null, callerCt, lostLease: true).ConfigureAwait(false);
                    return GuardedToolExecution.Stop(run, StepResult.Lost());
                }
                catch (OperationCanceledException) when (stepCt.IsCancellationRequested && !callerCt.IsCancellationRequested)
                {
                    // A call started by this worker has not run yet, so only a call of an earlier worker has an unknown result.
                    var interrupted = wasAlreadyActive ? run : run with { ActiveToolCall = null };
                    return GuardedToolExecution.Stop(run, await StopInterruptedAsync(interrupted, fence, activity, "the start of a tool", callerCt).ConfigureAwait(false));
                }
                catch (Exception ex) when (!wasAlreadyActive && ex is not OutOfMemoryException)
                {
                    // An error of the journal or a cancellation by the caller: the tool did not start, and with the start mark the next worker would
                    // take its result for unknown and close the run.
                    await UnmarkToolCallAsync(run, fence, call, ex, callerCt).ConfigureAwait(false);
                    throw;
                }

                if (claim is null)
                {
                    return GuardedToolExecution.Stop(run, (await StopIfStartedAsync(run, fence, call.CallId, call.ToolName, callerCt).ConfigureAwait(false))!.Value);
                }

                if (claim.Action == ToolExecutionAction.Replay)
                {
                    if (claim.Snapshot.ExecuteResult?.Value is { } json
                        && JsonSerializer.Deserialize(json, AgentRunInternalJson.Default.AgentRunToolJournalOutcome) is { } replayed)
                    {
                        return new GuardedToolExecution(
                            run,
                            new ToolInvokeOutcome(replayed.ResultText, replayed.IsError, replayed.TouchedUntrusted, null),
                            replayed.GuardState,
                            null);
                    }

                    var missingReplay = await CheckpointStopRecordAsync(
                        run, fence, AgentRunStatus.Failed, AgentRunStepKind.Failed,
                        AgentRunLimitReason.None,
                        $"The execution journal has no result to replay for tool '{call.ToolName}' - stopped without running it again.",
                        "ToolExecutionUncertain", null, callerCt).ConfigureAwait(false);
                    return GuardedToolExecution.Stop(run, missingReplay is null ? StepResult.Lost() : StepResult.Ok(missingReplay));
                }

                if (claim.Action != ToolExecutionAction.Execute || claim.Fence is not { } journalFence || journalFence == Guid.Empty)
                {
                    var uncertain = await CheckpointStopRecordAsync(
                        run, fence, AgentRunStatus.Failed, AgentRunStepKind.Failed,
                        AgentRunLimitReason.None,
                        $"The previous call of tool '{call.ToolName}' has an uncertain state in the journal ({claim.Action}) - stopped without running it again.",
                        "ToolExecutionUncertain", null, callerCt).ConfigureAwait(false);
                    return GuardedToolExecution.Stop(run, uncertain is null ? StepResult.Lost() : StepResult.Ok(uncertain));
                }

                if (!wasAlreadyActive && callerCt.IsCancellationRequested)
                {
                    // The journal answered after the caller had cancelled.
                    await FinishJournalAsync(run, call, limit => _toolJournal.ReleaseAsync(run.Tenant, activeCall.ExecutionId, journalFence, limit)).ConfigureAwait(false);
                    var cancelled = new OperationCanceledException(callerCt);
                    await UnmarkToolCallAsync(run, fence, call, cancelled, callerCt).ConfigureAwait(false);
                    throw cancelled;
                }

                var journalOutcome = await InvokeToolSafelyAsync(run, fence, tool, call, wasAlreadyActive, activity, leaseLostCts, stepCt, callerCt,
                    limit => _toolJournal.ReleaseAsync(run.Tenant, activeCall.ExecutionId, journalFence, limit)).ConfigureAwait(false);
                if (journalOutcome.TerminalResult is not null)
                {
                    if (journalOutcome.NotStarted && journalOutcome.TerminalResult.Value.LeaseLost)
                        await UnmarkToolCallAsync(run, fence, call, null, callerCt, lostLease: true).ConfigureAwait(false);
                    await FinishJournalAsync(run, call, limit => journalOutcome.NotStarted
                        ? _toolJournal.ReleaseAsync(run.Tenant, activeCall.ExecutionId, journalFence, limit)
                        : _toolJournal.MarkUncertainAsync(run.Tenant, activeCall.ExecutionId, journalFence, ToolExecutionFailure.Canceled, limit)).ConfigureAwait(false);
                    return GuardedToolExecution.Stop(run, journalOutcome.TerminalResult.Value);
                }

                var touched = journalOutcome.TouchedUntrusted || state.HasUntrustedData(null);
                var mergedGuard = ExtractGuardState(run.GuardState, state);

                // An error of the journal does not take away the result that is in memory: the checkpoint saves it, and it waits longer for the database.
                await FinishJournalAsync(run, call, limit => _toolJournal.CompleteAsync(
                    run.Tenant, activeCall.ExecutionId, journalFence, JournalPayload(journalOutcome, touched, mergedGuard), limit)).ConfigureAwait(false);

                return new GuardedToolExecution(
                    run,
                    journalOutcome with { TouchedUntrusted = touched },
                    mergedGuard,
                    null);
            }

            // Without a tool execution journal, an existing start marker means the previous worker failed
            // after the tool started and before the checkpoint, so the execution is not repeated blindly.
            if (wasAlreadyActive && !isSelfJournaled)
            {
                var uncertain = await CheckpointStopRecordAsync(
                    run, fence, AgentRunStatus.Failed, AgentRunStepKind.Failed,
                    AgentRunLimitReason.None,
                    $"The previous worker stopped after starting tool '{call.ToolName}' and before saving the checkpoint - stopped without running it again.",
                    "ToolExecutionUncertain", null, callerCt).ConfigureAwait(false);
                return GuardedToolExecution.Stop(run, uncertain is null ? StepResult.Lost() : StepResult.Ok(uncertain));
            }

            var directOutcome = await InvokeToolSafelyAsync(run, fence, tool, call, wasAlreadyActive, activity, leaseLostCts, stepCt, callerCt).ConfigureAwait(false);
            if (directOutcome.TerminalResult is not null)
            {
                if (directOutcome.NotStarted && directOutcome.TerminalResult.Value.LeaseLost)
                    await UnmarkToolCallAsync(run, fence, call, null, callerCt, lostLease: true).ConfigureAwait(false);
                return GuardedToolExecution.Stop(run, directOutcome.TerminalResult.Value);
            }

            return new GuardedToolExecution(
                run,
                directOutcome with { TouchedUntrusted = directOutcome.TouchedUntrusted || state.HasUntrustedData(null) },
                ExtractGuardState(run.GuardState, state),
                null);
        }

        /// <summary>Closes the entry of a call. The wait has a limit, because the run keeps its lease until this ends; the checkpoint has the result.</summary>
        private async Task FinishJournalAsync(AgentRunRecord run, AgentRunToolCallSnapshot call, Func<CancellationToken, Task> finish)
        {
            try
            {
                using var limit = new CancellationTokenSource(JournaledAIFunction.FinalizeTimeout);
                await finish(limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogJournalFinalizeFailed(_logger, run.RunId, run.Tenant, call.ToolName, LoggedException.From(ex));
            }
        }

        private async Task<StepResult> ExecuteModelTurnAsync(
            AgentRunRecord run,
            Guid fence,
            AgentRunRequest request,
            AiActivity? activity,
            CancellationTokenSource leaseLostCts,
            CancellationToken stepCt,
            CancellationToken callerCt)
        {
            RequireCompatibleHistory(run);
            using var auditRun = AuditEvents is { Enabled: true } events ? events.UseRun(run) : null;
            var messages = ReconstructMessages(run.Messages);
            var options = BuildModelChatOptions(run, request);
            var previousPin = run.LiteLlmRevision?.RouteFingerprint;
            using var pin = new LiteLlmPinnedRequest.AgentStepPin(run.TaskName, previousPin, IsolateAgentHistory);
            // Read before the client runs, because it may change the options.
            var callsAllowed = options?.ToolMode is not NoneChatToolMode;
            var requiredFunction = ReleaseRequirement(run, options);

            ChatResponse response;
            using var usage = UsageScope.Begin();
            try
            {
                var client = _clientFactory(run.TaskName);
                stepCt.ThrowIfCancellationRequested();
                if (DeadlineReached(run))
                {
                    return await StopInterruptedAsync(run, fence, null, "the preparation of the model call", callerCt).ConfigureAwait(false);
                }

                response = await client.GetResponseAsync(messages, options, stepCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (leaseLostCts.IsCancellationRequested && !callerCt.IsCancellationRequested)
            {
                return StepResult.Lost();
            }
            catch (OperationCanceledException ex) when (stepCt.IsCancellationRequested && !callerCt.IsCancellationRequested)
            {
                var spent = TurnSpending.Of(usage, ex);
                return await StopInterruptedAsync(WithSpending(run, spent), fence, activity, "the model call", callerCt, spent).ConfigureAwait(false);
            }
            catch (LlmException llmEx) when (!llmEx.IsAiSwitchPaused && (llmEx.IsTransient || WaitsForQuota(llmEx))
                && ConsecutiveFailures(run) + 1 < MaxConsecutiveProviderFailures)
            {
                var waiting = await SaveTurnWithoutAnswerAsync(
                    run, fence, TurnSpending.Of(usage, llmEx), AgentRunStepKind.Failed,
                    WaitsForQuota(llmEx)
                        ? string.Create(System.Globalization.CultureInfo.InvariantCulture,
                            $"LLM provider quota exhausted ({llmEx.Kind}) - the run waits to be resumed after {llmEx.QuotaResetAt!.Value.UtcDateTime:yyyy-MM-dd HH:mm} UTC.")
                        : $"Transient LLM provider error ({llmEx.Kind}) - the run waits to be resumed.",
                    callerCt).ConfigureAwait(false);
                if (waiting is not { IsTerminal: false })
                {
                    return waiting is null ? StepResult.Lost() : StepResult.Ok(waiting);
                }

                llmEx.Data[RunIdContextKey] = run.RunId;
                throw;
            }
            catch (LlmException llmEx) when (llmEx.IsAiSwitchPaused)
            {
                var spent = TurnSpending.Of(usage, llmEx);
                var paused = spent.Charged
                    ? await SaveTurnWithoutAnswerAsync(run, fence, spent, AgentRunStepKind.Cancelled, "The AI switch paused the model call.", callerCt).ConfigureAwait(false)
                    : run;
                return paused is null ? StepResult.Lost() : new StepResult(paused, LeaseLost: false, SwitchPaused: !paused.IsTerminal);
            }
            catch (LlmException llmEx)
            {
                var isBudget = llmEx.Kind == LlmErrorKind.BudgetExceeded;
                var spent = TurnSpending.Of(usage, llmEx);
                var failed = await CheckpointStopRecordAsync(
                    WithSpending(run, spent),
                    fence,
                    isBudget ? AgentRunStatus.LimitExceeded : AgentRunStatus.Failed,
                    isBudget ? AgentRunStepKind.LimitExceeded : AgentRunStepKind.Failed,
                    isBudget ? AgentRunLimitReason.MaxTotalCost : AgentRunLimitReason.None,
                    isBudget ? "The budget blocked the model call." : $"LLM provider error ({llmEx.Kind}).",
                    llmEx.Kind.ToString(),
                    AgentRunValidation.Truncate(llmEx.Message, 512),
                    callerCt, spent).ConfigureAwait(false);
                return failed is null ? StepResult.Lost() : StepResult.Ok(failed);
            }
            catch (ToolCallException toolEx)
            {
                var spent = TurnSpending.Of(usage, toolEx);
                var failed = await CheckpointStopRecordAsync(
                    WithSpending(run, spent), fence, AgentRunStatus.Failed, AgentRunStepKind.Failed,
                    AgentRunLimitReason.None, $"Tool contract violation ({toolEx.Reason}).",
                    toolEx.Reason.ToString(), AgentRunValidation.Truncate(toolEx.Message, 512), callerCt, spent).ConfigureAwait(false);
                return failed is null ? StepResult.Lost() : StepResult.Ok(failed);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The caller's cancellation or an unexpected error of the client reaches the caller; only its cost is saved, if the lease allows it.
                var spent = TurnSpending.Of(usage, ex);
                if (spent.Charged)
                {
                    try
                    {
                        _ = await SaveTurnWithoutAnswerAsync(run, fence, spent, AgentRunStepKind.Cancelled,
                            callerCt.IsCancellationRequested ? "The caller cancelled the model call." : $"The model call ended with an error ({ex.GetType().Name}).",
                            callerCt).ConfigureAwait(false);
                    }
                    catch (Exception failure) when (failure is not OutOfMemoryException)
                    {
                        LogTurnCostNotSaved(_logger, run.RunId, run.Tenant, LoggedException.From(failure));
                        if (IsSaveUnknown(failure, run)) ex.Data[SaveUnknownKey] = run.RunId;
                    }
                }

                throw;
            }

            var now = _time.GetUtcNow().ToUniversalTime();
            var limits = run.Limits;
            var stepCost = response.GetCost();
            var stepCurrency = NormalizeCurrency(response.GetCurrency());
            // An application loop can return the price of just the final answer or an already combined price.
            // Use one total for the whole turn in both cases. Keep an invalid negative price for the check below.
            var charges = usage.Records;
            if (stepCost is not < 0m && (usage.CostIncomplete || charges.Any(static r => r.Operation == "abandoned")
                || (charges.Any(static r => r is { Operation: "chat", Success: true }) && charges.Count(static r => r.Success) > 1)))
            {
                var total = Pipeline.CallCostChatClient.Total(usage);
                stepCost = total?.Cost;
                stepCurrency = NormalizeCurrency(total?.Currency);
            }

            var limitCurrency = NormalizeCurrency(limits.Currency);
            var runCurrency = NormalizeCurrency(run.Currency);
            var modelAlias = response.GetModelAlias();
            var (inTokens, outTokens) = TurnSpending.Tokens(usage) ?? (response.Usage?.InputTokenCount ?? 0L, response.Usage?.OutputTokenCount ?? 0L);
            var newInTokens = run.TotalInputTokens + inTokens;
            var newOutTokens = run.TotalOutputTokens + outTokens;
            var newSteps = run.StepsCompleted + 1;

            // 1. Reject a negative cost without corrupting the cost total.
            if (stepCost is < 0m)
            {
                var invalidCost = await AppendTurnStopAsync(
                    run, fence, now, AgentRunStatus.Failed, AgentRunStepKind.Failed, AgentRunLimitReason.None,
                    "The model response returned a negative step cost.", "InvalidStepCost",
                    modelAlias, stepCost, stepCurrency, inTokens, outTokens,
                    run.TotalCost, run.Currency, newInTokens, newOutTokens, newSteps, [], callerCt).ConfigureAwait(false);
                return invalidCost is null ? StepResult.Lost() : StepResult.Ok(invalidCost);
            }

            // 2. Check currency consistency before adding the cost to the total (regardless of MaxTotalCost: currencies must never be mixed).
            if (stepCost is not null && CurrencyStop(run, stepCurrency) is { } currencyStop)
            {
                var mismatch = await AppendTurnStopAsync(
                    run, fence, now, AgentRunStatus.LimitExceeded, AgentRunStepKind.LimitExceeded, currencyStop.Reason,
                    currencyStop.Summary, currencyStop.Code, modelAlias, stepCost, stepCurrency, inTokens, outTokens,
                    run.TotalCost, run.Currency, newInTokens, newOutTokens, newSteps, [], callerCt).ConfigureAwait(false);
                return mismatch is null ? StepResult.Lost() : StepResult.Ok(mismatch);
            }

            var effectiveCurrency = stepCurrency ?? runCurrency ?? limitCurrency;
            var newTotalCost = run.TotalCost + (stepCost ?? 0m);

            // 3. Safety: a response stopped by the provider's content filter NEVER executes tool calls.
            if (response.FinishReason == ChatFinishReason.ContentFilter)
            {
                var filtered = await AppendTurnStopAsync(
                    run, fence, now, AgentRunStatus.Failed, AgentRunStepKind.Failed, AgentRunLimitReason.None,
                    "The model response was stopped by the provider's content filter - tool calls were withheld.",
                    "ContentFilter", modelAlias, stepCost, effectiveCurrency, inTokens, outTokens,
                    newTotalCost, effectiveCurrency, newInTokens, newOutTokens, newSteps, [], callerCt).ConfigureAwait(false);
                return filtered is null ? StepResult.Lost() : StepResult.Ok(filtered);
            }

            // 4. Convert messages (including ZiarnoTurnState) with safe handling of validation errors.
            List<AgentRunMessageSnapshot> snapshots;
            List<AgentRunToolCallSnapshot> pendingCalls;
            bool untrustedResult;
            int requestedCalls;
            try
            {
                (snapshots, pendingCalls, untrustedResult, requestedCalls) = SnapshotResponse(response.Messages, options, callsAllowed, requiredFunction);
            }
            catch (ArgumentException ex)
            {
                var badState = await AppendTurnStopAsync(
                    run, fence, now, AgentRunStatus.Failed, AgentRunStepKind.Failed, AgentRunLimitReason.None,
                    AgentRunValidation.Truncate($"Invalid turn state of the model response: {ex.Message}", 512)!,
                    "InvalidTurnState", modelAlias, stepCost, effectiveCurrency, inTokens, outTokens,
                    newTotalCost, effectiveCurrency, newInTokens, newOutTokens, newSteps, [], callerCt).ConfigureAwait(false);
                return badState is null ? StepResult.Lost() : StepResult.Ok(badState);
            }

            // A call cut off by the output limit may look complete although its arguments are not. A call the client has run is complete.
            if (response.FinishReason == ChatFinishReason.Length && requestedCalls > 0)
            {
                var truncated = await AppendTurnStopAsync(
                    run, fence, now, AgentRunStatus.Failed, AgentRunStepKind.Failed, AgentRunLimitReason.None,
                    "The model response was cut off by the output limit inside a tool call - tool calls were withheld.",
                    nameof(LlmErrorKind.OutputTruncated), modelAlias, stepCost, effectiveCurrency, inTokens, outTokens,
                    newTotalCost, effectiveCurrency, newInTokens, newOutTokens, newSteps, [], callerCt).ConfigureAwait(false);
                return truncated is null ? StepResult.Lost() : StepResult.Ok(truncated);
            }

            if (untrustedResult)
            {
                run = run with { HasUntrustedToolData = true };
            }

            if (snapshots.Count == 0 && !string.IsNullOrEmpty(response.Text))
            {
                snapshots.Add(new AgentRunMessageSnapshot("assistant", response.Text));
            }

            // A client that ignores cancellation can answer after the deadline: the usage counts, the answer does not complete the run.
            if (now > run.DeadlineUtc)
            {
                var late = await AppendTurnStopAsync(
                    run, fence, now, AgentRunStatus.LimitExceeded, AgentRunStepKind.LimitExceeded, AgentRunLimitReason.MaxDuration,
                    "The maximum run duration was exceeded during the model call.",
                    "max_duration", modelAlias, stepCost, effectiveCurrency, inTokens, outTokens,
                    newTotalCost, effectiveCurrency, newInTokens, newOutTokens, newSteps, snapshots, callerCt).ConfigureAwait(false);
                return late is null ? StepResult.Lost() : StepResult.Ok(late);
            }

            // 5. Check for an unknown cost and the MaxTotalCost threshold.
            if (CostStop(limits, stepCost, newTotalCost, callsModelAgain: requestedCalls > 0) is { } costStop)
            {
                var overBudget = await AppendTurnStopAsync(
                    run, fence, now, AgentRunStatus.LimitExceeded, AgentRunStepKind.LimitExceeded, costStop.Reason,
                    costStop.Summary, costStop.Code, modelAlias, stepCost, effectiveCurrency, inTokens, outTokens,
                    newTotalCost, effectiveCurrency, newInTokens, newOutTokens, newSteps, snapshots, callerCt).ConfigureAwait(false);
                return overBudget is null ? StepResult.Lost() : StepResult.Ok(overBudget);
            }

            if (requestedCalls == 0)
            {
                var finalText = response.Text ?? snapshots.LastOrDefault(s => s.Role == "assistant")?.Text ?? "";
                // Return the partial answer but let the application distinguish it from a complete response.
                var cutOff = response.FinishReason == ChatFinishReason.Length;
                var ending = cutOff ? "The output limit truncated the final answer." : "The model returned the final answer.";
                var completedCheckpoint = new AgentRunCheckpoint
                {
                    ExpectedVersion = run.Version,
                    LeaseFence = fence,
                    NewStatus = AgentRunStatus.Completed,
                    Step = new AgentRunStepRecord(
                        0,
                        AgentRunStepKind.Completed,
                        now,
                        Summary: ending,
                        ModelAlias: modelAlias,
                        StepCost: stepCost,
                        Currency: effectiveCurrency,
                        InputTokens: inTokens,
                        OutputTokens: outTokens),
                    LiteLlmRevision = LiteLlmPinnedRequest.AgentStepPin.ReadReceipt(run.TaskName),
                    AppendMessages = snapshots,
                    PendingApproval = null,
                    PendingToolCalls = [],
                    HasUntrustedToolData = run.HasUntrustedToolData,
                    GuardState = run.GuardState,
                    FinalText = finalText,
                    ErrorCode = cutOff ? nameof(LlmErrorKind.OutputTruncated) : null,
                    ErrorMessage = cutOff ? ending : null,
                    TotalCost = newTotalCost,
                    Currency = effectiveCurrency,
                    TotalInputTokens = newInTokens,
                    TotalOutputTokens = newOutTokens,
                    StepsCompleted = newSteps,
                };
                var completed = await SaveAnswerAsync(run, completedCheckpoint, callerCt).ConfigureAwait(false);
                return completed is null ? StepResult.Lost() : StepResult.Ok(completed);
            }

            var modelCheckpoint = new AgentRunCheckpoint
            {
                ExpectedVersion = run.Version,
                LeaseFence = fence,
                NewStatus = AgentRunStatus.Running,
                Step = new AgentRunStepRecord(
                    0,
                    AgentRunStepKind.ModelTurn,
                    now,
                    Summary: $"The model requested {requestedCalls} tool calls.",
                    ModelAlias: modelAlias,
                    StepCost: stepCost,
                    Currency: effectiveCurrency,
                    InputTokens: inTokens,
                    OutputTokens: outTokens),
                LiteLlmRevision = LiteLlmPinnedRequest.AgentStepPin.ReadReceipt(run.TaskName),
                AppendMessages = snapshots,
                PendingApproval = null,
                PendingToolCalls = pendingCalls,
                HasUntrustedToolData = run.HasUntrustedToolData,
                GuardState = run.GuardState,
                TotalCost = newTotalCost,
                Currency = effectiveCurrency,
                TotalInputTokens = newInTokens,
                TotalOutputTokens = newOutTokens,
                StepsCompleted = newSteps,
                ExtendLeaseUntilUtc = _time.GetUtcNow().ToUniversalTime() + limits.LeaseDuration,
            };
            var nextRun = await SaveAnswerAsync(run, modelCheckpoint, callerCt).ConfigureAwait(false);
            return nextRun is null ? StepResult.Lost() : StepResult.Ok(nextRun);
        }

        /// <summary>
        /// Saves a model turn without an answer in a run that goes on. What it cost goes through the same limits as the cost of an answer, and
        /// without an answer the run needs another model call, so a cost over a limit ends the run here. No ErrorCode while the run goes on: stores
        /// do not clear it, so it would stay in a run that later completes successfully.
        /// </summary>
        private Task<AgentRunRecord?> SaveTurnWithoutAnswerAsync(
            AgentRunRecord run, Guid fence, TurnSpending spent, AgentRunStepKind kind, string summary, CancellationToken ct)
        {
            var updated = WithSpending(run, spent);
            LimitStop? stop = !spent.Charged ? null
                : spent.Cost is not null && CurrencyStop(run, spent.Currency) is { } mismatch ? mismatch
                : CostStop(run.Limits, spent.Cost, updated.TotalCost, callsModelAgain: true);
            return stop is { } limit
                ? CheckpointStopRecordAsync(updated, fence, AgentRunStatus.LimitExceeded, AgentRunStepKind.LimitExceeded, limit.Reason,
                    limit.Summary, limit.Code, summary, ct, spent)
                : CheckpointStopRecordAsync(updated, fence, AgentRunStatus.Running, kind, AgentRunLimitReason.None, summary, null, null, ct, spent);
        }

        /// <summary>A cost in a currency other than that of the run or of its limit; it is never added to the total.</summary>
        private static LimitStop? CurrencyStop(AgentRunRecord run, string? currency)
        {
            var limitCurrency = NormalizeCurrency(run.Limits.Currency);
            var runCurrency = NormalizeCurrency(run.Currency);
            return (limitCurrency is not null && !string.Equals(currency, limitCurrency, StringComparison.OrdinalIgnoreCase))
                || (runCurrency is not null && !string.Equals(currency, runCurrency, StringComparison.OrdinalIgnoreCase))
                || (runCurrency is null && run.TotalCost > 0m && currency is not null)
                ? new LimitStop(AgentRunLimitReason.CurrencyMismatch,
                    "The currency of the model turn cost does not match the currency of the run or of the budget limit.", "currency_mismatch")
                : null;
        }

        /// <summary>An unknown cost or an exceeded <see cref="AgentRunLimits.MaxTotalCost"/>. A run that needs the model again also stops at the limit itself.</summary>
        private static LimitStop? CostStop(AgentRunLimits limits, decimal? cost, decimal total, bool callsModelAgain) =>
            limits.MaxTotalCost is not { } max ? null
            : cost is null && limits.RequireKnownCostWhenBudgeted
                ? new LimitStop(AgentRunLimitReason.UnknownStepCost, "The model turn did not return a known cost while the run has an active budget limit.", "unknown_step_cost")
            : total > max || (callsModelAgain && total >= max)
                ? new LimitStop(AgentRunLimitReason.MaxTotalCost, "The maximum cost budget of the run was exceeded.", "max_total_cost")
            : null;

        /// <summary>Adds what a model turn without an answer has cost to the totals of the run, so that the run agrees with the budget.</summary>
        private static AgentRunRecord WithSpending(AgentRunRecord run, TurnSpending spent)
        {
            var added = spent.Cost is { } cost && CurrencyStop(run, spent.Currency) is null ? cost : 0m;
            return run with
            {
                TotalCost = run.TotalCost + added,
                Currency = run.Currency ?? (added > 0m ? spent.Currency : null),
                TotalInputTokens = run.TotalInputTokens + spent.InputTokens,
                TotalOutputTokens = run.TotalOutputTokens + spent.OutputTokens,
            };
        }

        /// <summary>Failed turns at the end of the history. A cancelled turn says nothing about the provider, so it neither counts nor ends the series.</summary>
        private static int ConsecutiveFailures(AgentRunRecord run) => run.Steps.Reverse()
            .Where(static s => s.Kind != AgentRunStepKind.Cancelled).TakeWhile(static s => s.Kind == AgentRunStepKind.Failed).Count();

        /// <summary>
        /// The messages of a response and the calls that still have to run. A client with its own tool loop returns calls together with their
        /// results: such a call is finished and stays in the history. A result belongs to a call with the same identifier in its turn, that is
        /// since the last assistant message after results, because some servers number calls from the beginning in every turn.
        /// <c>Untrusted</c>: a finished call of a tool that the <see cref="Toolbox"/> does not know as trusted returned data.
        /// When the request forbade calls (<see cref="ChatToolMode.None"/>), only finished calls stay. A call of another function than
        /// <paramref name="requiredFunction"/> gets its refusal at once and is not pending. <c>Requested</c>: pending and refused calls.
        /// </summary>
        /// <exception cref="ArgumentException">The results do not say which calls have run.</exception>
        private (List<AgentRunMessageSnapshot> Messages, List<AgentRunToolCallSnapshot> Pending, bool Untrusted, int Requested) SnapshotResponse(
            IEnumerable<ChatMessage> response, ChatOptions? options, bool callsAllowed, string? requiredFunction)
        {
            var untrusted = false;
            var messages = response.SelectMany(SplitResults).ToList();
            // Once: a second conversion of a result or of the arguments of a call can give something else. The calls are converted below.
            var texts = messages.ConvertAll(static m => AgentRunMessageSnapshot.FromChatMessage(m, withCalls: false));
            var finished = new HashSet<FunctionCallContent>(ReferenceEqualityComparer.Instance);
            var open = new List<FunctionCallContent>();
            var answered = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < messages.Count; i++)
            {
                var message = messages[i];
                var calls = message.Contents.OfType<FunctionCallContent>().ToList();
                if (answered.Count > 0 && (message.Role == ChatRole.Assistant || calls.Count > 0))
                {
                    if (open.Exists(static c => !c.InformationalOnly))
                    {
                        throw new ArgumentException("The conversation goes on although a tool call has no result.");
                    }

                    open.Clear();
                    answered.Clear();
                }

                open.AddRange(calls);
                foreach (var result in texts[i].ToolResults ?? [])
                {
                    var call = string.IsNullOrWhiteSpace(result.CallId) ? null : open.Find(c => string.Equals(c.CallId, result.CallId, StringComparison.Ordinal));
                    if (call is null)
                    {
                        throw new ArgumentException("A tool result does not belong to any call of its turn.");
                    }

                    open.Remove(call);
                    finished.Add(call);
                    answered.Add(result.CallId);
                    untrusted |= !IsTrusted(call.Name) && (result.IsError || result.ResultText.Length > 0);
                }
            }

            if (open.Exists(c => !c.InformationalOnly && c.CallId is { } id && answered.Contains(id)))
            {
                throw new ArgumentException("Several tool calls share an identifier and only some of them have a result.");
            }

            var snapshots = new List<AgentRunMessageSnapshot>(messages.Count);
            var pending = new List<AgentRunToolCallSnapshot>();
            var refused = new List<AgentRunToolResultSnapshot>();
            if (finished.Any(c => c.Name == requiredFunction))
            {
                requiredFunction = null;
            }

            for (var i = 0; i < messages.Count; i++)
            {
                List<AgentRunToolCallSnapshot>? saved = null;
                foreach (var call in messages[i].Contents.OfType<FunctionCallContent>())
                {
                    var done = finished.Contains(call);
                    if (done || (callsAllowed && !call.InformationalOnly))
                    {
                        var snapshot = AgentRunMessageSnapshot.FromCall(call);
                        if (!done && ToolArguments.LacksArguments(ToolRoundChatClient.Find(options?.Tools, call.Name), call))
                        {
                            snapshot = snapshot with { InvalidArguments = true };   // the record does not keep the blank text
                        }

                        (saved ??= []).Add(snapshot);
                        if (!done && requiredFunction is not null && call.Name != requiredFunction)
                        {
                            refused.Add(new AgentRunToolResultSnapshot(snapshot.CallId, ToolLoopChatClient.RequiredFunctionNotice(requiredFunction), IsError: true));
                        }
                        else if (!done)
                        {
                            pending.Add(snapshot);
                        }
                    }
                }

                snapshots.Add(texts[i] with { ToolCalls = saved });
            }

            if (refused.Count > 0)
            {
                snapshots.Add(new AgentRunMessageSnapshot("tool", ToolResults: refused));
            }

            return (snapshots, pending, untrusted, pending.Count + refused.Count);
        }

        /// <summary>
        /// The options of the request apply to every step, but <see cref="RequiredChatToolMode"/> is over once the run has called the function (or any
        /// function, when none is named), as in a tool loop: a provider that is told to call it in every step can never answer. This also holds for a
        /// call that was refused, because a model that cannot give correct arguments has to be able to say so. Returns the function that is still required.
        /// </summary>
        private static string? ReleaseRequirement(AgentRunRecord run, ChatOptions? options)
        {
            if (options?.ToolMode is not RequiredChatToolMode mode)
            {
                return null;
            }

            if (run.Messages.Reverse().TakeWhile(static m => m.Role != "user")
                .Any(m => m.ToolCalls?.Any(c => mode.RequiredFunctionName is not { } required || c.ToolName == required) == true))
            {
                options.ToolMode = null;
                return null;
            }

            return mode.RequiredFunctionName;
        }

        /// <summary>Moves tool results out of an assistant message, because providers read them only from a message with the tool role.</summary>
        private static IEnumerable<ChatMessage> SplitResults(ChatMessage message)
        {
            if (message.Role != ChatRole.Assistant || !message.Contents.Any(static c => c is FunctionResultContent))
            {
                yield return message;
                yield break;
            }

            ChatMessage? part = null;
            var first = true;
            foreach (var content in message.Contents)
            {
                var role = content is FunctionResultContent ? ChatRole.Tool : ChatRole.Assistant;
                if (part is not null && part.Role != role)
                {
                    yield return part;
                    part = null;
                }

                if (part is null)
                {
                    part = new ChatMessage(role, new List<AIContent>());
                    if (first && role == ChatRole.Assistant)
                    {
                        part.AdditionalProperties = message.AdditionalProperties;   // the provider's record of the turn starts with its first part
                        first = false;
                    }
                }

                part.Contents.Add(content);
            }

            if (part is not null)
            {
                yield return part;
            }
        }

        private bool IsTrusted(string toolName) => _toolbox?.TryGetToolMetadata(toolName, out _, out var trusted) == true && trusted;

        /// <summary>Why a call must not enter its tool; null when it may. A check that fails refuses the call too, because the model can send another one.</summary>
        private string? ArgumentRefusal(AgentRunRecord run, AIFunction tool, AgentRunToolCallSnapshot call, bool beforeApproval = false)
        {
            try
            {
                var content = new FunctionCallContent(call.CallId, call.ToolName, AgentRunMessageSnapshot.ParseArguments(call.ArgumentsJson));
                return beforeApproval ? ToolArguments.ApprovalRefusal(tool, content) : ToolArguments.SchemaRefusal(tool, content, detailedErrors: false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogArgumentCheckFailed(_logger, call.ToolName, run.RunId, run.Tenant, LoggedException.From(ex));
                return ToolLoopChatClient.InvalidArgumentsNotice;
            }
        }

        private async Task<ToolInvokeOutcome> InvokeToolSafelyAsync(
            AgentRunRecord run,
            Guid fence,
            AIFunction tool,
            AgentRunToolCallSnapshot call,
            bool startedEarlier,
            AiActivity? activity,
            CancellationTokenSource leaseLostCts,
            CancellationToken stepCt,
            CancellationToken callerCt,
            Func<CancellationToken, Task>? releaseJournal = null)
        {
            var isTrusted = IsTrusted(call.ToolName);
            var invoked = startedEarlier;
            // Such a call only reads the journal of the tool, so an error says nothing about the write, which may be done.
            var readsJournal = startedEarlier && tool.GetService(typeof(JournaledAIFunction)) is not null;
            try
            {
                stepCt.ThrowIfCancellationRequested();
                if (DeadlineReached(run))
                {
                    return new ToolInvokeOutcome("", true, false, await StopInterruptedAsync(
                        invoked ? run : run with { ActiveToolCall = null }, fence, null, "the start of a tool", callerCt).ConfigureAwait(false)) { NotStarted = !invoked };
                }

                var args = new AIFunctionArguments(AgentRunMessageSnapshot.ParseArguments(call.ArgumentsJson));
                invoked = true;
                var raw = await tool.InvokeAsync(args, stepCt).ConfigureAwait(false);
                var formatted = FormatToolResult(raw, run.Limits.MaxToolResultChars);
                var touchedUntrusted = !isTrusted && !string.IsNullOrEmpty(formatted);
                return new ToolInvokeOutcome(formatted, IsError: false, TouchedUntrusted: touchedUntrusted, null);
            }
            catch (OperationCanceledException ex) when (leaseLostCts.IsCancellationRequested && !callerCt.IsCancellationRequested)
            {
                return new ToolInvokeOutcome("", true, false, StepResult.Lost())
                {
                    NotStarted = !startedEarlier && (!invoked || ToolStart.NeverRan(ex, tool)),
                };
            }
            catch (OperationCanceledException ex) when (stepCt.IsCancellationRequested && !callerCt.IsCancellationRequested)
            {
                invoked = startedEarlier || (invoked && !ToolStart.WasMissed(ex, tool));
                return new ToolInvokeOutcome("", true, false, await StopInterruptedAsync(
                    invoked ? run : run with { ActiveToolCall = null }, fence, activity, "tool execution", callerCt).ConfigureAwait(false)) { NotStarted = !invoked };
            }
            catch (Exception ex) when (!startedEarlier && ex is not OutOfMemoryException && ToolStart.WasMissed(ex, tool))
            {
                await LeaveNotStartedAsync(ex).ConfigureAwait(false);   // it certainly did not start: the same as when the journal of the runner refuses the call
                throw;
            }
            catch (OperationCanceledException ex) when (callerCt.IsCancellationRequested)
            {
                if (!invoked) await LeaveNotStartedAsync(ex).ConfigureAwait(false);   // cancelled while the start mark was being saved
                throw;
            }
            catch (Exception ex) when (readsJournal && ex is not OutOfMemoryException and not ToolExecutionException { Kind: not ToolExecutionErrorKind.InProgress })
            {
                // The journal is not available, or the lease of the earlier process has not expired yet. The start mark stays: a later resume asks again.
                throw;
            }
            catch (ToolExecutionException tex)
            {
                var failed = await CheckpointStopRecordAsync(
                    run, fence, AgentRunStatus.Failed, AgentRunStepKind.Failed,
                    AgentRunLimitReason.None, $"The execution journal of tool '{call.ToolName}' blocked the step ({tex.Kind}).",
                    "ToolExecutionUncertain", tex.Kind.ToString(), callerCt).ConfigureAwait(false);
                return new ToolInvokeOutcome("", true, !isTrusted, failed is null ? StepResult.Lost() : StepResult.Ok(failed));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !IsSaveUnknown(ex, run))
            {
                // Also covers a timeout inside the tool (for example TaskCanceledException from HttpClient.Timeout).
                var touchedUntrusted = !isTrusted;
                if (run.FailOnToolException)
                {
                    var failed = await CheckpointStopRecordAsync(
                        run, fence, AgentRunStatus.Failed, AgentRunStepKind.Failed,
                        AgentRunLimitReason.None, $"Exception in tool {call.ToolName} ({ex.GetType().Name}).",
                        "ToolException", ex.GetType().Name, callerCt).ConfigureAwait(false);
                    return new ToolInvokeOutcome("", true, touchedUntrusted, failed is null ? StepResult.Lost() : StepResult.Ok(failed));
                }

                // Never pass the raw ex.Message from a tool into the durable history (it may contain SQL or PII).
                return new ToolInvokeOutcome(
                    (ZiarnoTexts.Polish
                        ? $"Błąd wykonania narzędzia „{call.ToolName}” ({ex.GetType().Name})."
                        : $"Tool '{call.ToolName}' failed ({ex.GetType().Name})."),
                    IsError: true,
                    TouchedUntrusted: touchedUntrusted,
                    null);
            }

            // An entry left in the journal would make a resumed run take the result of the call for unknown and close the run.
            async Task LeaveNotStartedAsync(Exception leaving)
            {
                if (releaseJournal is not null) await FinishJournalAsync(run, call, releaseJournal).ConfigureAwait(false);
                await UnmarkToolCallAsync(run, fence, call, leaving, callerCt).ConfigureAwait(false);
            }
        }

        private async ValueTask<bool> VerifyApprovedWritePolicyAsync(AgentRunRecord run, AgentRunRequest request, CancellationToken ct)
        {
            if (run.WriteMode == ToolWriteMode.ReadOnly)
            {
                return false;
            }

            if (request.WritePolicyVerifierAsync is null)
            {
                return true;
            }

            var context = BuildToolContext(run, request);
            try
            {
                var snapshot = await request.WritePolicyVerifierAsync(context, ct).ConfigureAwait(false);
                if (snapshot is null || snapshot.Mode == ToolWriteMode.ReadOnly)
                {
                    return false;
                }

                if (run.WritePolicyVersion is not null
                    && !string.Equals(snapshot.Version, run.WritePolicyVersion, StringComparison.Ordinal))
                {
                    return false;
                }

                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogWritePolicyCheckFailed(_logger, run.RunId, run.Tenant, LoggedException.From(ex));
                return false;
            }
        }

        private ToolContext BuildToolContext(
            AgentRunRecord run,
            AgentRunRequest request,
            AgentRunToolCallSnapshot? activeCall = null,
            string? executionId = null,
            bool approvedByHuman = false)
        {
            // A person has already approved it, so Toolbox does not hold this one write as it would an automatic one.
            var mode = approvedByHuman && run.WriteMode == ToolWriteMode.AutoExecute ? ToolWriteMode.Suggest : run.WriteMode;
            var effectiveUntrustedInput = request.UntrustedInput || run.InitialUntrustedInput || run.HasUntrustedToolData;
            // The latch for untrusted tool results (HasUntrustedToolData) blocks AutoExecute writes also for tools listed
            // in UntrustedInputExemptTools, exactly as Toolbox.ContextualFunction does within a single turn.
            var exempt = run.HasUntrustedToolData ? null : request.UntrustedInputExemptTools;

            var items = request.ToolItems is { Count: > 0 }
                ? new Dictionary<string, object?>(request.ToolItems, StringComparer.Ordinal)
                : new Dictionary<string, object?>(3, StringComparer.Ordinal);
            items[RunIdContextKey] = run.RunId;
            if (activeCall is not null)
            {
                items[CallIdContextKey] = activeCall.CallId;
            }

            if (executionId is not null)
            {
                items[ExecutionIdContextKey] = executionId;
            }

            return new ToolContext(run.Tenant, run.User, mode)
            {
                Items = items,
                GuardCriteria = request.GuardCriteria,
                UntrustedInput = effectiveUntrustedInput,
                WritePolicyVersion = mode == ToolWriteMode.AutoExecute ? run.WritePolicyVersion : null,
                WritePolicyVerifierAsync = mode == ToolWriteMode.AutoExecute && request.WritePolicyVerifierAsync is { } verify
                    ? async (context, ct) =>
                    {
                        // The write starts right after this check, so a check that ignored the cancellation must not let it through.
                        var policy = await verify(context, ct).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                        return DeadlineReached(run) ? null : policy;
                    }
                    : null,
                UntrustedInputExemptTools = exempt,
                ResumesStartedCall = activeCall is not null && string.Equals(run.ActiveToolCall?.CallId, activeCall.CallId, StringComparison.Ordinal),
            };
        }

        private (IList<AITool> Tools, InjectionState State) BuildAuthorizedTools(
            AgentRunRecord run,
            AgentRunRequest request,
            AgentRunToolCallSnapshot? activeCall = null,
            string? executionId = null,
            bool approvedByHuman = false)
        {
            var state = CreateSeededState(run);
            if (_toolbox is null)
            {
                return ([], state);
            }

            var audit = AuditEvents is { Enabled: true } events && activeCall is not null
                ? events.WrapTool(_audit, run, activeCall, executionId, _toolbox)
                : _audit;
            var tools = _toolbox.ForWithState(BuildToolContext(run, request, activeCall, executionId, approvedByHuman), state, audit, _logger);
            return (tools, state);
        }

        private static InjectionState CreateSeededState(AgentRunRecord run)
        {
            var state = new InjectionState(perTurn: false);
            state.Seed(
                detected: run.GuardState?.InjectionDetected == true,
                guardFailed: run.GuardState?.GuardFailed == true,
                untrustedData: run.HasUntrustedToolData,
                policyChanged: run.GuardState?.PolicyChanged == true,
                observedPolicyVersion: run.GuardState?.ObservedPolicyVersion);
            return state;
        }

        private static AgentRunGuardState? ExtractGuardState(AgentRunGuardState? previous, InjectionState state)
        {
            var detected = state.IsDetected(null);
            var guardFailed = state.IsGuardFailed(null);
            var policyChanged = state.IsPolicyChanged(null);
            var observed = state.GetObservedPolicyVersion(null);
            if (previous is null && !detected && !guardFailed && !policyChanged && observed is null)
            {
                return null;
            }

            return AgentRunGuardState.Merge(
                previous,
                new AgentRunGuardState(detected, guardFailed, policyChanged, observed));
        }

        private ChatOptions? BuildModelChatOptions(AgentRunRecord run, AgentRunRequest request)
        {
            var options = request.ChatOptions?.Clone() ?? new ChatOptions();
            RequireRegisteredToolOptions(options);
            options.AdditionalProperties?.Remove(LlmBudget.OptionKey);   // the payer is the verified context of the run
            var (authorized, _) = BuildAuthorizedTools(run, request);

            // Keep non-function tools (for example HostedWebSearchTool) from the caller's options next to the Toolbox declarations.
            List<AITool>? preservedNonFunction = null;
            if (options.Tools is { Count: > 0 })
            {
                foreach (var existing in options.Tools)
                {
                    if (existing is not AIFunctionDeclaration)
                    {
                        (preservedNonFunction ??= []).Add(existing);
                    }
                }
            }

            if (authorized.Count > 0 || preservedNonFunction is { Count: > 0 })
            {
                var combined = new List<AITool>(authorized.Count + (preservedNonFunction?.Count ?? 0));
                foreach (var item in authorized)
                {
                    if (item is AIFunctionDeclaration decl)
                    {
                        // A bare declaration (not an AIFunction) switches ToolLoopChatClient to single-round mode,
                        // so DurableAgentRunner itself saves a checkpoint before every tool call.
                        combined.Add(AIFunctionFactory.CreateDeclaration(
                            decl.Name, decl.Description, decl.JsonSchema, decl.ReturnJsonSchema));
                    }
                    else
                    {
                        combined.Add(item);
                    }
                }

                if (preservedNonFunction is not null)
                {
                    combined.AddRange(preservedNonFunction);
                }

                options.Tools = combined;
            }
            else if (_toolbox is not null)
            {
                options.Tools = null;
            }

            return options;
        }

        private static AIFunction? FindAuthorizedFunction(IList<AITool> tools, string name)
        {
            for (var i = 0; i < tools.Count; i++)
            {
                if (tools[i] is AIFunction fn && string.Equals(fn.Name, name, StringComparison.Ordinal))
                {
                    return fn;
                }
            }

            return null;
        }

        private static List<ChatMessage> ReconstructMessages(IReadOnlyList<AgentRunMessageSnapshot> snapshots)
        {
            var result = new List<ChatMessage>(snapshots.Count);
            for (var i = 0; i < snapshots.Count; i++)
            {
                var snap = snapshots[i];
                if (snap.Role == "tool" && snap.ToolResults is { Count: > 0 }
                    && result.Count > 0 && result[^1].Role == ChatRole.Tool)
                {
                    // Merge adjacent tool results from the same round into one ChatRole.Tool message for full provider compatibility.
                    foreach (var tr in snap.ToolResults)
                    {
                        result[^1].Contents.Add(new FunctionResultContent(tr.CallId, tr.ResultText));
                    }

                    continue;
                }

                result.Add(snap.ToChatMessage());
            }

            return result;
        }

        private static List<AgentRunMessageSnapshot> BuildInitialMessages(AgentRunRequest request)
        {
            var list = new List<AgentRunMessageSnapshot>();
            if (!string.IsNullOrWhiteSpace(request.SystemInstructions))
            {
                list.Add(new AgentRunMessageSnapshot("system", request.SystemInstructions));
            }

            if (request.InitialHistory is { Count: > 0 })
            {
                foreach (var msg in request.InitialHistory)
                {
                    list.Add(AgentRunMessageSnapshot.FromChatMessage(msg));
                }
            }

            list.Add(new AgentRunMessageSnapshot("user", request.Prompt));
            return list;
        }

        /// <summary>
        /// The result to replay after a crash. The journal holds 64 KiB, and in JSON a non-ASCII letter or a quotation mark takes 6 bytes, so
        /// a long result is shortened only here; the current run gets all of it. The tool has already run, so an exception would lose its effect.
        /// </summary>
        private static ToolStoredResult JournalPayload(ToolInvokeOutcome outcome, bool touched, AgentRunGuardState? guard)
        {
            for (var max = Math.Max(outcome.ResultText.Length, 256); ; max /= 2)
            {
                var json = JsonSerializer.Serialize(
                    new AgentRunToolJournalOutcome(FormatToolResult(outcome.ResultText, max), outcome.IsError, touched, guard),
                    AgentRunInternalJson.Default.AgentRunToolJournalOutcome);
                if (max <= 256 || Encoding.UTF8.GetByteCount(json) <= ToolStoredResult.MaxBytes)
                {
                    return ToolStoredResult.FromValue(json);
                }
            }
        }

        internal static string FormatToolResult(object? raw, int maxChars)
        {
            var text = raw switch
            {
                null => "",
                string s => s,
                IEnumerable<AIContent> contents => string.Join('\n', contents.OfType<TextContent>().Select(static t => t.Text)),
                TextContent tc => tc.Text ?? "",
                _ => AgentRunMessageSnapshot.FormatResultObject(raw),
            };

            // A JSON result and a result in <tool_data> tags are shortened by whole items, with the tag closed.
            return (text.Length > maxChars ? ToolResultShortener.TryShorten(text, maxChars) : null) ?? AgentRunValidation.Truncate(text, maxChars) ?? "";
        }

        private static string? NormalizeCurrency(string? currency) =>
            string.IsNullOrWhiteSpace(currency) ? null : currency.Trim().ToUpperInvariant();

        private Task<AgentRunRecord?> AppendTurnStopAsync(
            AgentRunRecord run,
            Guid fence,
            DateTimeOffset now,
            AgentRunStatus status,
            AgentRunStepKind kind,
            AgentRunLimitReason reason,
            string summary,
            string errorCode,
            string? modelAlias,
            decimal? stepCost,
            string? stepCurrency,
            long inTokens,
            long outTokens,
            decimal totalCost,
            string? totalCurrency,
            long newInTokens,
            long newOutTokens,
            int newSteps,
            IReadOnlyList<AgentRunMessageSnapshot> snapshots,
            CancellationToken ct) =>
            SaveAnswerAsync(run, new AgentRunCheckpoint
            {
                ExpectedVersion = run.Version,
                LeaseFence = fence,
                NewStatus = status,
                LimitReason = reason,
                Step = new AgentRunStepRecord(
                    0,
                    kind,
                    now,
                    Summary: summary,
                    ModelAlias: modelAlias,
                    StepCost: stepCost,
                    Currency: stepCurrency,
                    InputTokens: inTokens,
                    OutputTokens: outTokens,
                    LimitReason: reason),
                LiteLlmRevision = LiteLlmPinnedRequest.AgentStepPin.ReadReceipt(run.TaskName),
                AppendMessages = snapshots,
                PendingApproval = null,
                PendingToolCalls = [],
                HasUntrustedToolData = run.HasUntrustedToolData,
                GuardState = run.GuardState,
                ErrorCode = errorCode,
                ErrorMessage = summary,
                TotalCost = totalCost,
                Currency = totalCurrency,
                TotalInputTokens = newInTokens,
                TotalOutputTokens = newOutTokens,
                StepsCompleted = newSteps,
            }, ct);

        private async Task<AgentRunExecutionResult?> CheckpointStopAsync(
            AgentRunRecord run,
            Guid fence,
            AgentRunStatus status,
            AgentRunStepKind kind,
            AgentRunLimitReason limitReason,
            string? summary,
            string? errorCode,
            string? errorMessage,
            CancellationToken ct)
        {
            var updated = await CheckpointStopRecordAsync(
                run, fence, status, kind, limitReason, summary, StopCode(run, errorCode), errorMessage, ct).ConfigureAwait(false);
            return updated is null ? null : new AgentRunExecutionResult(updated, ExecutedAnyStep: true);
        }

        private Task<AgentRunRecord?> CheckpointStopRecordAsync(
            AgentRunRecord run,
            Guid fence,
            AgentRunStatus status,
            AgentRunStepKind kind,
            AgentRunLimitReason limitReason,
            string? summary,
            string? errorCode,
            string? errorMessage,
            CancellationToken ct,
            TurnSpending spent = default)
        {
            var checkpoint = new AgentRunCheckpoint
            {
                ExpectedVersion = run.Version,
                LeaseFence = fence,
                NewStatus = status,
                LimitReason = limitReason,
                Step = new AgentRunStepRecord(0, kind, _time.GetUtcNow().ToUniversalTime(), Summary: summary, StepCost: spent.Cost,
                    Currency: spent.Currency, InputTokens: spent.Charged ? spent.InputTokens : null, OutputTokens: spent.Charged ? spent.OutputTokens : null,
                    LimitReason: limitReason),
                PendingApproval = null,
                PendingToolCalls = [],
                HasUntrustedToolData = run.HasUntrustedToolData,
                GuardState = run.GuardState,
                ErrorCode = errorCode,
                ErrorMessage = errorMessage,
                TotalCost = run.TotalCost,
                Currency = run.Currency,
                TotalInputTokens = run.TotalInputTokens,
                TotalOutputTokens = run.TotalOutputTokens,
                StepsCompleted = run.StepsCompleted,
            };
            return spent.Charged ? SaveAnswerAsync(run, checkpoint, ct) : AppendCheckpointAsync(run, checkpoint, ct);
        }

        /// <summary>
        /// A checkpoint says what has already happened (a charge, a tool result), so it is saved also after the caller's cancellation. The
        /// store gets <see cref="SaveWindow"/> for it, and after a cancellation <see cref="SaveTimeout"/> from the start of the saving or from a later cancellation.
        /// </summary>
        private async Task<AgentRunRecord?> AppendCheckpointAsync(AgentRunRecord run, AgentRunCheckpoint checkpoint, CancellationToken callerCt)
        {
            using var saveCts = new CancellationTokenSource(SaveWindow, _time);
            using var saveLimit = callerCt.UnsafeRegister(static cts => ((CancellationTokenSource)cts!).CancelAfter(SaveTimeout), saveCts);
            try
            {
                return await WithinAsync(SaveCheckpointAsync(run, checkpoint, saveCts.Token), saveCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && saveCts.IsCancellationRequested)
            {
                ex.Data[SaveUnknownKey] = run.RunId;
                if (callerCt.IsCancellationRequested) throw;
                throw SaveUnknown(run, ex);
            }
        }

        /// <summary>
        /// Forward cancellation immediately. If the store times out, reconcile the marker under the original lease before
        /// releasing it, so a call that never started can be retried.
        /// </summary>
        private async Task<AgentRunRecord?> MarkToolCallStartedAsync(
            AgentRunRecord run, Guid fence, AgentRunActiveToolCall call, DateTimeOffset extendUntil, CancellationToken callerCt)
        {
            callerCt.ThrowIfCancellationRequested();
            using var saveCts = new CancellationTokenSource(SaveWindow, _time);
            using var storeCts = CancellationTokenSource.CreateLinkedTokenSource(callerCt, saveCts.Token);
            try
            {
                return await WithinAsync(_store.MarkToolCallStartedAsync(
                    run.Tenant, run.RunId, run.Version, fence, call, extendUntil, storeCts.Token), storeCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                var snapshot = new AgentRunToolCallSnapshot(call.CallId, call.ToolName, call.ArgumentsJson);
                if (saveCts.IsCancellationRequested && !callerCt.IsCancellationRequested)
                {
                    var unknown = SaveUnknown(run, ex, keepLease: false);
                    await UnmarkToolCallAsync(run, fence, snapshot, unknown, callerCt, call.ExecutionId).ConfigureAwait(false);
                    throw unknown;
                }

                await UnmarkToolCallAsync(run, fence, snapshot, ex, callerCt, call.ExecutionId).ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>
        /// A separate type instead of a cancellation: the caller has cancelled nothing, and after the deadline of the run a cancellation would look like
        /// an interrupted step and start another saving to the same store.
        /// </summary>
        private static TimeoutException SaveUnknown(AgentRunRecord run, Exception error, bool keepLease = true) =>
            new("The store did not confirm that a step of the agent run was saved, so it is unknown whether it is.", error)
            {
                Data = { [RunIdContextKey] = run.RunId, [SaveUnknownKey] = keepLease ? run.RunId : null },
            };

        /// <summary>The run identifier tells the saving of this run from an exception of an agent that runs inside a tool or a client.</summary>
        private static bool IsSaveUnknown(Exception error, AgentRunRecord run) =>
            error.Data[SaveUnknownKey] is string runId && string.Equals(runId, run.RunId, StringComparison.Ordinal);

        /// <summary>Waits for a store that may ignore its token. Nobody waits for what it does after the limit, so its error is only observed.</summary>
        private static async Task<T> WithinAsync<T>(Task<T> work, CancellationToken limit)
        {
            await WithinAsync((Task)work, limit).ConfigureAwait(false);
            return await work.ConfigureAwait(false);
        }

        private static async Task WithinAsync(Task work, CancellationToken limit)
        {
            try
            {
                await work.WaitAsync(limit).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _ = work.ContinueWith(static late => late.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }
        }

        /// <summary>
        /// The checkpoint of a model turn that has been paid for. After an error of the store it is saved once more, because the next resume would pay for
        /// the model again without knowing about this cost. The version of the run protects against saving it twice, and a refusal of the store (a changed
        /// version, a lost lease) is not an error and is not repeated. Both attempts and the read that decides after two errors share one
        /// <see cref="SaveWindow"/>, and after the caller's cancellation one <see cref="SaveTimeout"/>. An error of the store leaves this method only when
        /// the read found nothing saved, or after a cancellation.
        /// </summary>
        private async Task<AgentRunRecord?> SaveAnswerAsync(AgentRunRecord run, AgentRunCheckpoint checkpoint, CancellationToken callerCt)
        {
            using var saveCts = new CancellationTokenSource(SaveWindow, _time);
            using var saveLimit = callerCt.UnsafeRegister(static cts => ((CancellationTokenSource)cts!).CancelAfter(SaveTimeout), saveCts);
            try
            {
                return await WithinAsync(SaveCheckpointAsync(run, checkpoint, saveCts.Token), saveCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                var unknown = saveCts.IsCancellationRequested;
                if (!unknown)
                {
                    try
                    {
                        return await WithinAsync(SaveCheckpointAsync(run, checkpoint, saveCts.Token), saveCts.Token).ConfigureAwait(false)
                            ?? await WithinAsync(FindSavedAsync(run, checkpoint, saveCts.Token), saveCts.Token).ConfigureAwait(false);
                    }
                    catch (Exception again) when (again is not OutOfMemoryException)
                    {
                        LogTurnCostNotSaved(_logger, run.RunId, run.Tenant, LoggedException.From(again));
                        unknown = saveCts.IsCancellationRequested;   // the second attempt may still be saved, so a read would decide nothing
                    }
                }

                if (!unknown)
                {
                    try
                    {
                        if (await WithinAsync(FindSavedAsync(run, checkpoint, saveCts.Token), saveCts.Token).ConfigureAwait(false) is { } saved)
                        {
                            return saved;
                        }
                    }
                    catch (Exception read) when (read is not OutOfMemoryException)
                    {
                        unknown = true;
                    }
                }

                if (!unknown) throw;
                ex.Data[SaveUnknownKey] = run.RunId;
                if (callerCt.IsCancellationRequested) throw;
                throw SaveUnknown(run, ex);
            }
        }

        private async Task<AgentRunRecord?> SaveCheckpointAsync(AgentRunRecord run, AgentRunCheckpoint checkpoint, CancellationToken cancellationToken)
        {
            var updated = await _store.AppendCheckpointAsync(run.Tenant, run.RunId, checkpoint, cancellationToken).ConfigureAwait(false);
            if (updated is not null) await AuditEndAsync(updated).ConfigureAwait(false);
            return updated;
        }

        /// <summary>The record of a checkpoint whose first attempt was saved although its answer was lost.</summary>
        private async Task<AgentRunRecord?> FindSavedAsync(AgentRunRecord run, AgentRunCheckpoint checkpoint, CancellationToken cancellationToken)
        {
            var latest = await _store.GetAsync(run.Tenant, run.RunId, cancellationToken).ConfigureAwait(false);
            if (latest is null || !IsSaved(latest, run, checkpoint)) return null;
            await AuditEndAsync(latest).ConfigureAwait(false);   // the failed attempt ended before its audit event
            return latest;
        }

        /// <summary>The record is what this checkpoint makes of the run. A store takes the lease away from a run that does not go on.</summary>
        private static bool IsSaved(AgentRunRecord latest, AgentRunRecord run, AgentRunCheckpoint checkpoint) =>
            latest.Version == run.Version + 1 && latest.Status == checkpoint.NewStatus && latest.StepsCompleted == checkpoint.StepsCompleted
            && latest.Steps is [.., var last] && last.Kind == checkpoint.Step.Kind
            && (latest.LeaseFence == checkpoint.LeaseFence || latest.Status != AgentRunStatus.Running && latest.LeaseFence == Guid.Empty);

        private async ValueTask AuditEndAsync(AgentRunRecord saved)
        {
            if (saved.Status != AgentRunStatus.Running && AuditEvents is { Enabled: true } events)
                await events.RunAsync(saved).ConfigureAwait(false);
        }

        private async Task<AgentRunExecutionResult> ContendedResultAsync(AgentRunRecord fallback, bool executedAny, CancellationToken ct)
        {
            var latest = await _store.GetAsync(fallback.Tenant, fallback.RunId, ct).ConfigureAwait(false) ?? fallback;
            return new AgentRunExecutionResult(latest, executedAny, LeaseContended: !latest.IsTerminal);
        }

        private void RequireRegisteredToolOptions(ChatOptions? options)
        {
            if (_toolbox?.IsCatalogSealed == true && options is not null
                && (options.Tools is { Count: > 0 } || options.RawRepresentationFactory is not null
                    || options.AdditionalProperties is { Count: > 0 }))
                throw new ArgumentException("A sealed catalog requires options without tools and provider extensions.", nameof(options));

            // Without a Toolbox the chat loop would run the function in the middle of a model step: no write mode, approval or checkpoint.
            if (_toolbox is null && options?.Tools?.Any(static tool => tool is AIFunction) == true)
                throw new ArgumentException("A durable run executes tools only from a Toolbox: pass a Toolbox instead of functions in ChatOptions.Tools.", nameof(options));

            // The session brings its own executable functions, also next to a Toolbox.
            if (OnDemandToolSession.From(options) is not null)
                throw new ArgumentException("A durable run executes tools only from a Toolbox: ChatOptions must not carry an on-demand tool session.", nameof(options));
        }

        private AgentRunRequest ValidateRequest(AgentRunRequest request, bool requirePrompt)
        {
            ArgumentNullException.ThrowIfNull(request);
            RequireRegisteredToolOptions(request.ChatOptions);
            AgentRunValidation.ValidateId(request.Tenant, nameof(request.Tenant));
            AgentRunValidation.ValidateOptionalId(request.User, nameof(request.User));
            AgentRunValidation.ValidateOptionalId(request.Scope, nameof(request.Scope));
            AgentRunValidation.ValidatePayerId(request.Tenant, nameof(request.Tenant));
            AgentRunValidation.ValidatePayerId(request.User, nameof(request.User));
            AgentRunValidation.ValidatePayerId(request.Scope, nameof(request.Scope));
            AgentRunValidation.ValidateOptionalId(request.IdempotencyKey, nameof(request.IdempotencyKey));
            AgentRunValidation.ValidateId(request.TaskName, nameof(request.TaskName));
            if (request.ChatOptions?.AdditionalProperties?.TryGetValue(LlmBudget.OptionKey, out var value) == true && value is BudgetSubject payer
                && (payer.Tenant, payer.User, payer.Scope) != (request.Tenant, request.User, request.Scope))
            {
                throw new ArgumentException("A durable run is paid by its own tenant, user and scope: ChatOptions carries a different payer.", nameof(request));
            }

            if (IsolateAgentHistory)
            {
                if (!AiAuditContext.IsLabel(request.User) || !AiAuditContext.IsLabel(request.Scope)
                    || !AiAuditContext.IsLabel(request.Tenant))
                    throw new UnauthorizedAccessException("Isolated history requires a tenant, a user and a scope.");
                var chatOptions = request.ChatOptions?.Clone();
                if (request.InitialHistory is { Count: > 0 }
                    || chatOptions is { ConversationId: not null } or { RawRepresentationFactory: not null }
                        or { AdditionalProperties.Count: > 0 })
                    throw new ArgumentException("The profile requires history saved by the agent and declarative options without a session.", nameof(request));
                request = request with { InitialHistory = null, ChatOptions = chatOptions };
            }
            if (requirePrompt && string.IsNullOrWhiteSpace(request.Prompt))
            {
                throw new ArgumentException("The agent run prompt must not be empty.", nameof(request));
            }

            if (!Enum.IsDefined(request.WriteMode))
            {
                throw new ArgumentOutOfRangeException(nameof(request), request.WriteMode, "Unknown ToolWriteMode value.");
            }

            if (request.WritePolicyVersion is not null)
            {
                _ = ToolWritePolicy.ValidateVersion(request.WritePolicyVersion, nameof(request));
                if (request.WritePolicyVerifierAsync is null)
                {
                    throw new InvalidOperationException("Setting WritePolicyVersion requires WritePolicyVerifierAsync to be configured.");
                }
            }

            ArgumentNullException.ThrowIfNull(request.Limits);
            request.Limits.Validate();

            // The caller may change the list while the run is verified and leased, so everything from here on reads this copy.
            return request with { UntrustedInputExemptTools = request.UntrustedInputExemptTools is { } exempt ? Array.AsReadOnly(exempt.ToArray()) : null };
        }

        private async ValueTask<ZiarnoContextVerification> VerifyContextAsync(AgentRunRecord run, string? tool, CancellationToken ct)
        {
            var stored = new ZiarnoContext(run.Tenant, run.User) { Scope = run.Scope };
            if (IsolateAgentHistory && ZiarnoContext.Capture() is { AiOperation: not null } caller
                && (caller.Tenant, caller.User, caller.Scope) == (run.Tenant, run.User, run.Scope))
            {
                stored = stored with { AiOperation = caller.AiOperation };
            }
            var verification = _contextVerifier is null ? ZiarnoContextVerification.Verified(stored)
                : await _contextVerifier.VerifyAsync(stored, run.Tenant, run.User, run.Scope, ct).ConfigureAwait(false);
            if (!(RequireVerifiedIdentity || IsolateAgentHistory) || !verification.IsVerified)
                return verification;
            var step = Access(run, tool is null ? AgentRunAccessKind.Model : AgentRunAccessKind.Tool, tool);
            var actor = await FindActorAsync(step, ct).ConfigureAwait(false);
            return actor is null
                ? ZiarnoContextVerification.Denied("The run requires a current confirmation of the user and of the right to execute the step.")
                : ZiarnoContextVerification.VerifiedWithActor(verification.Context, actor);
        }

        private static AgentRunAuthorizationRequest Access(AgentRunRecord run, AgentRunAccessKind kind, string? tool = null) =>
            new(run.RunId, run.Tenant, run.User, run.Scope, run.TaskName, run.WriteMode, kind, tool);

        private async ValueTask<AiAuditContext?> FindActorAsync(AgentRunAuthorizationRequest request, CancellationToken ct)
        {
            if (Authority is null || !AiAuditContext.IsLabel(request.User)) return null;
            var actor = await Authority.Verify(request, ct).ConfigureAwait(false);
            return actor is not null && (actor.Tenant, actor.User, actor.Scope) == (request.Tenant, request.User, request.Scope) ? actor : null;
        }

        private async ValueTask<AiAuditContext?> DemandAccessAsync(AgentRunAuthorizationRequest request, CancellationToken ct)
        {
            if (!(RequireVerifiedIdentity || IsolateAgentHistory)) return null;
            var actor = await FindActorAsync(request, ct).ConfigureAwait(false);
            if (actor is not null) return actor;
            if (AuditEvents is { Enabled: true } audit)
                await audit.AgentAccessDeniedAsync(request).ConfigureAwait(false);
            throw new UnauthorizedAccessException("No current permission for the operation on the run.");
        }

        private void RequireCompatibleHistory(AgentRunRecord run)
        {
            if (IsolateAgentHistory != (run.RequestFingerprint?.StartsWith(IsolatedHistoryFingerprintPrefix, StringComparison.Ordinal) == true))
                throw new UnauthorizedAccessException("The run was created under a different history profile.");
        }

        private static void RequireSameIdentity(AgentRunRecord run, AgentRunRequest request)
        {
            if ((run.Tenant, run.User, run.Scope) != (request.Tenant, request.User, request.Scope))
                throw new UnauthorizedAccessException("The run belongs to a different user or scope.");
        }

        private void ValidateResumeConfiguration(AgentRunRecord run, AgentRunRequest request)
        {
            RequireSameIdentity(run, request);
            if (!string.Equals(run.TaskName, request.TaskName, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Cannot resume the run with a different task ('{request.TaskName}' instead of '{run.TaskName}').");
            }

            if (run.WriteMode != request.WriteMode)
            {
                throw new InvalidOperationException(
                    $"Cannot resume a run created in write mode {run.WriteMode} with a request in mode {request.WriteMode}.");
            }

            if (!run.Limits.MatchesPersisted(request.Limits))
            {
                throw new InvalidOperationException("Cannot resume the run with limits other than those saved when it was created.");
            }

            if (!Equals(run.ActivityOwner, request.ActivityOwner))
            {
                throw new InvalidOperationException("Cannot resume the run with an activity owner other than the one saved when it was created.");
            }

            if (!string.Equals(run.WritePolicyVersion, request.WritePolicyVersion, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Cannot resume the run with a write policy version other than the one saved when it was created.");
            }

            // An observed policy version also proves the verifier in a record saved without the flag.
            if (request.WritePolicyVerifierAsync is null
                && (run.RequiresWritePolicyVerifier || run.GuardState?.ObservedPolicyVersion is not null))
            {
                throw new InvalidOperationException("Cannot resume the run without WritePolicyVerifierAsync: it was created with a write policy verifier.");
            }

            if (request.UntrustedInputExemptTools?.FirstOrDefault(tool => run.UntrustedInputExemptTools?.Contains(tool, StringComparer.Ordinal) != true) is { } added)
            {
                throw new InvalidOperationException(
                    $"Cannot resume the run with a new exemption from the write hold: tool '{added}' is not among the UntrustedInputExemptTools saved " +
                    "when the run was created (a record without the saved list has no exemptions).");
            }

            if (AgentRunToolProtection.From(_toolbox) is { } protection && run.ToolProtection?.WeakenedBy(protection) is { } weakened)
            {
                throw new InvalidOperationException(
                    $"Cannot resume the run with a Toolbox that protects writes less than the one it was created with ({weakened}).");
            }

            if (run.FailOnToolException != request.FailOnToolException)
            {
                throw new InvalidOperationException("Cannot resume the run with a different FailOnToolException setting.");
            }
        }

        /// <summary>
        /// A started call keeps the identifier saved at its start: an older version, which may have already done the write, could have
        /// assigned it. A new call counts in which model turn the same CallId appears, because some servers number calls from the beginning,
        /// and how many calls with this CallId already have a result in that turn, because one response can repeat it.
        /// </summary>
        private static string ToolExecutionId(AgentRunRecord run, string callId)
        {
            if (run.ActiveToolCall is { } active && string.Equals(active.CallId, callId, StringComparison.Ordinal))
            {
                return active.ExecutionId;
            }

            var occurrence = 0;
            var answered = 0;
            var counted = false;
            foreach (var message in run.Messages)
            {
                if (message.Role != "assistant")
                {
                    counted = false;
                    answered += message.ToolResults?.Count(r => string.Equals(r.CallId, callId, StringComparison.Ordinal)) ?? 0;
                }
                else if (!counted && message.ToolCalls?.Any(c => string.Equals(c.CallId, callId, StringComparison.Ordinal)) == true)
                {
                    counted = true;
                    occurrence++;
                    answered = 0;
                }
            }

            return ComputeToolExecutionId(run.RunId, callId, occurrence, answered);
        }

        internal static string ComputeToolExecutionId(string runId, string callId, int occurrence = 1, int answered = 0)
        {
            // The first occurrence has the form from before the numbering, so runs in progress find their journal entries.
            var framed = answered > 0
                ? string.Create(CultureInfo.InvariantCulture, $"ziarno-agent-run-tool:3|{runId.Length}:{runId}|{callId.Length}:{callId}|{occurrence}|{answered}")
                : occurrence <= 1
                ? string.Create(CultureInfo.InvariantCulture, $"ziarno-agent-run-tool:1|{runId.Length}:{runId}|{callId.Length}:{callId}")
                : string.Create(CultureInfo.InvariantCulture, $"ziarno-agent-run-tool:2|{runId.Length}:{runId}|{callId.Length}:{callId}|{occurrence}");
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(framed)));
        }

        private static string ComputeArgumentsHash(string? argumentsJson) =>
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(argumentsJson ?? "{}")));

        private sealed class LeaseExpiryTracker(DateTimeOffset initialUtc)
        {
            private long _utcTicks = initialUtc.ToUniversalTime().UtcTicks;

            public void Update(DateTimeOffset valueUtc) => Interlocked.Exchange(ref _utcTicks, valueUtc.ToUniversalTime().UtcTicks);

            public DateTimeOffset GetUtc() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);
        }

        private readonly record struct GuardedToolExecution(
            AgentRunRecord Run,
            ToolInvokeOutcome Outcome,
            AgentRunGuardState? GuardState,
            StepResult? TerminalResult)
        {
            public static GuardedToolExecution Stop(AgentRunRecord run, StepResult terminal) =>
                new(run, default, null, terminal);
        }

        private readonly record struct StepResult(AgentRunRecord? Run, bool LeaseLost, bool SwitchPaused = false)
        {
            public static StepResult Ok(AgentRunRecord run) => new(run, false);
            public static StepResult Lost() => new(null, true);
        }

        /// <summary>A limit that ends the run, with what the record says about it.</summary>
        private readonly record struct LimitStop(AgentRunLimitReason Reason, string Summary, string Code);

        /// <summary>
        /// What the provider charged for a model turn that ended without an answer: generations that were interrupted, broken or rejected after the
        /// provider had produced them. A request the provider refused costs nothing (<see cref="Charged"/> is false).
        /// </summary>
        private readonly record struct TurnSpending(bool Charged, decimal? Cost, string? Currency, long InputTokens, long OutputTokens)
        {
            public static TurnSpending Of(UsageScope usage, Exception error)
            {
                if (!usage.Records.Any(static r => r.Success || r.Operation == "abandoned"))
                {
                    // A client without the cost layer leaves the usage on the error: the turn was charged for, the price is not known.
                    return BilledUsage.Take(error) is { } left
                        ? new(true, null, null, left.InputTokenCount ?? 0, left.OutputTokenCount ?? 0)
                        : default;
                }

                var total = Pipeline.CallCostChatClient.Total(usage);
                var (input, output) = Tokens(usage) ?? default;
                return new(true, total?.Cost, NormalizeCurrency(total?.Currency), input, output);
            }

            /// <summary>
            /// Tokens of every charged attempt of the turn, also those before a successful retry, which the usage of the response leaves out.
            /// Null for a client without the cost layer.
            /// </summary>
            public static (long Input, long Output)? Tokens(UsageScope usage)
            {
                var records = usage.Records.Where(static r => r.Operation is "chat" or "abandoned").ToList();
                return records.Count == 0 ? null : (records.Sum(static r => r.InputTokens), records.Sum(static r => r.OutputTokens));
            }
        }

        private readonly record struct ToolInvokeOutcome(
            string ResultText, bool IsError, bool TouchedUntrusted, StepResult? TerminalResult)
        {
            /// <summary>The step ended before the tool was entered, and the run no longer names the call as started.</summary>
            public bool NotStarted { get; init; }
        }

        [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to release the lease of run {RunId} ({Tenant})")]
        private static partial void LogLeaseReleaseFailed(ILogger logger, string runId, string tenant, LoggedException exception);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to renew the lease of run {RunId} ({Tenant})")]
        private static partial void LogLeaseRenewFailed(ILogger logger, string runId, string tenant, LoggedException exception);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to save the cost of a model call of run {RunId} ({Tenant})")]
        private static partial void LogTurnCostNotSaved(ILogger logger, string runId, string tenant, LoggedException exception);

        [LoggerMessage(Level = LogLevel.Warning, Message = "The arguments of {ToolName} in run {RunId} ({Tenant}) could not be checked; not executed, the model gets an argument error")]
        private static partial void LogArgumentCheckFailed(ILogger logger, string toolName, string runId, string tenant, LoggedException exception);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to mark the interruption of tool step {ToolName} in the journal of run {RunId} ({Tenant})")]
        private static partial void LogJournalFinalizeFailed(ILogger logger, string runId, string tenant, string toolName, LoggedException exception);

        [LoggerMessage(Level = LogLevel.Warning, Message = "The post-approval write policy verifier for run {RunId} ({Tenant}) reported an error - execution blocked")]
        private static partial void LogWritePolicyCheckFailed(ILogger logger, string runId, string tenant, LoggedException exception);
    }
}

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>Registers durable agent runs (<see cref="DurableAgentRunner"/>) in DI.</summary>
    [Experimental(ZiarnoDiagnostics.DurableRuns)]
    public static class ZiarnoAgentRunsServiceCollectionExtensions
    {
        /// <summary>
        /// Registers <see cref="InMemoryAgentRunStore"/> as the default <see cref="IAgentRunStore"/> and
        /// <see cref="DurableAgentRunner"/> as a scoped service, with full support for <see cref="ZiarnoContextVerifier"/>.
        /// </summary>
        public static IServiceCollection AddZiarnoDurableAgentRuns(this IServiceCollection services)
        {
            ArgumentNullException.ThrowIfNull(services);
            services.TryAddSingleton<IAgentRunStore>(sp => new InMemoryAgentRunStore(sp.GetService<TimeProvider>()));
            services.TryAddScoped<DurableAgentRunner>(sp => new DurableAgentRunner(
                sp.GetRequiredService<IZiarno>(),
                sp.GetRequiredService<IAgentRunStore>(),
                sp.GetService<Toolbox>(),
                sp.GetService<IToolAuditSink>(),
                sp.GetService<IAiActivityCoordinator>(),
                sp.GetService<ZiarnoContextVerifier>(),
                sp.GetService<TimeProvider>(),
                sp.GetService<ILogger<DurableAgentRunner>>(),
                sp.GetService<IToolExecutionJournal>())
            {
                AuditEvents = sp.GetService<AiAuditEmitter>(),
                SwitchGate = sp.GetService<IAiSwitchGate>(),
                IsolateAgentHistory = sp.GetService<IOptions<ZiarnoOptions>>()?.Value.Transport.IsolateAgentHistory == true,
                RequireVerifiedIdentity = sp.GetService<IOptions<ZiarnoOptions>>()?.Value.Transport.RequireVerifiedAgentIdentity == true
                    || sp.GetService<AgentRunAuthorizationCallback>() is not null,
                Authority = sp.GetService<AgentRunAuthorizationCallback>(),
            });
            return services;
        }

        /// <summary>Checks the user's current right to a specific operation on a run, using the application's trusted directory.</summary>
        public static IServiceCollection AddZiarnoAgentRunAuthorization(this IServiceCollection services,
            Func<IServiceProvider, AgentRunAuthorizationRequest, CancellationToken, ValueTask<AiAuditContext?>> verify)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(verify);
            services.Replace(ServiceDescriptor.Scoped(sp => new AgentRunAuthorizationCallback((request, ct) => verify(sp, request, ct))));
            return services;
        }
    }
}
