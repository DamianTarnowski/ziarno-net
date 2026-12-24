using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Ziarno.Tools.Execution;

namespace Ziarno.Tools;

public sealed partial class Toolbox
{
    /// <summary>
    /// Opt-in to durable drafts: Suggest prepares, AutoExecute executes, ReadOnly hides the write.
    /// V1 requires a writing tool with trusted:true and a direct WithJournal; the whole tool list of the turn must come from the session.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolDrafts)]
    public ToolDraftSession ForDrafts(ToolContext context, ToolDraftOptions options, IToolAuditSink? audit = null, ILogger? logger = null) =>
        ForDrafts(context, options, extraReadTools: null, audit, logger);

    /// <summary>
    /// Opt-in to durable drafts with additional read-only tools (e.g. <c>show_*</c> widgets from <c>UiCatalog</c>
    /// or screen navigation of a UI layer): each additional tool passes through the same session observer and data
    /// guard, and an attempt to pass a writing tool ends with <see cref="ToolDraftFailure.Unsupported"/>.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolDrafts)]
    public ToolDraftSession ForDrafts(
        ToolContext context,
        ToolDraftOptions options,
        IEnumerable<ToolDraftExtraTool>? extraReadTools,
        IToolAuditSink? audit = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        var pinnedPolicyVersion = context.WritePolicyVersion is null
            ? null
            : ToolWritePolicy.ValidateVersion(context.WritePolicyVersion, nameof(context));
        ToolWritePolicy.ValidateVersionVerifierPairing(context, nameof(context));
        var exemptTools = ToolWritePolicy.BuildExemptToolSet(context.UntrustedInputExemptTools, UntrustedWritePolicy, nameof(context));
        var effectiveLogger = logger ?? NullLogger.Instance;

        var session = new ToolDraftSession(this, context, options, pinnedPolicyVersion, exemptTools, effectiveLogger);
        var tools = new List<AITool>();
        var names = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (function, writes, trusted) in Entries)
        {
            if (!names.Add(function.Name)) throw new ToolDraftException(ToolDraftFailure.Unsupported);
            var journal = writes ? JournalOf(function) : null;
            if (writes && (!trusted || journal is null)) throw new ToolDraftException(ToolDraftFailure.Unsupported);
            if (writes && context.Mode == ToolWriteMode.ReadOnly) continue;
            var preparing = writes && context.Mode == ToolWriteMode.Suggest;
            AIFunction inner = journal is not null ? new SessionWriteFunction(function, journal, session, preparing) : function;
            var contextual = new ContextualFunction(this, inner, writes, trusted, session.Injection, context, audit, effectiveLogger,
                holdSuggestions: preparing, auditSuffix: preparing ? ":draft" : "",
                pinnedPolicyVersion: pinnedPolicyVersion, untrustedInputExemptTools: exemptTools);
            tools.Add(new DraftObservedFunction(contextual, session));
        }

        if (extraReadTools is not null)
        {
            foreach (var extra in extraReadTools)
            {
                if (extra.Function is null) throw new ArgumentNullException(nameof(extraReadTools));
                if (extra.Function.GetService(typeof(JournaledAIFunction)) is not null
                    || extra.Function.GetService(typeof(ApprovalRequiredAIFunction)) is not null
                    || extra.Function.GetService(typeof(IToolDraftObserver)) is not null
                    || extra.Function.GetService(typeof(IToolWriteMetadata)) is IToolWriteMetadata { Writes: true }
                    || extra.Function.GetService(typeof(GeneratedAIFunction)) is GeneratedAIFunction { Writes: true })
                {
                    throw new ToolDraftException(ToolDraftFailure.Unsupported);
                }

                ThrowIfContextInSchema(extra.Function);
                if (!names.Add(extra.Function.Name)) throw new ToolDraftException(ToolDraftFailure.Unsupported);

                var contextual = new ContextualFunction(
                    this,
                    extra.Function,
                    writes: false,
                    trusted: extra.Trusted,
                    session.Injection,
                    context,
                    audit,
                    effectiveLogger,
                    holdSuggestions: false,
                    auditSuffix: "");
                tools.Add(new DraftObservedFunction(contextual, session));
            }
        }

        session.SetTools(tools);
        return session;
    }

    /// <summary>
    /// Executes an existing application click without chat and without Ziarno's IInjectionGuard. The loader reads only the application's trusted store,
    /// and authorizeAsync always checks access to the resource anew, also for a replay. The callback itself may use the application's AI services.
    /// Just before the write the draft is checked once more: one that was rejected, removed or changed in any way in the meantime ends with
    /// <see cref="ToolDraftFailure.NotFound"/>. With an <see cref="IStartableToolDraftStore"/> this check also closes the draft for rejection and replacement.
    /// A draft that expires while the execution journal answers is not executed either (<see cref="ToolDraftFailure.Expired"/>); its claim is then
    /// withdrawn (<see cref="IToolExecutionJournal.ReleaseAsync"/>), so a renewed draft with the same execution identifier can run.
    /// <para>
    /// A write that has already started can still be finished after <see cref="ToolDraft.ExpiresAt"/>, when the guard holds new writes, or after a change of the
    /// guard or write policy: the journal returns its result or calls <see cref="ToolJournalOptions.Recover"/>, and never starts a new write. The journal has
    /// to implement <see cref="IExistingToolExecutionJournal"/> for that. <see cref="ToolWriteMode.ReadOnly"/> in <paramref name="context"/> refuses this too.
    /// </para>
    /// <para>
    /// Pass in <paramref name="approvalHash"/> the <see cref="ToolDraft.ApprovalHash"/> of the version shown to the user. When the store holds another
    /// version, nothing is executed and the reason is <see cref="ToolDraftFailure.Changed"/>. Without the hash a click is not tied to what was on the
    /// screen: the stored version is executed, also one with other arguments, or a renewed proposal the user has not seen.
    /// </para>
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolDrafts)]
    public async Task<object?> ExecuteDraftAsync(string id, ToolContext context, ToolDraftResource resource, IToolDraftStore store,
        Func<ToolDraftAuthorization, CancellationToken, ValueTask> authorizeAsync, IToolAuditSink? audit = null, ILogger? logger = null,
        TimeProvider? timeProvider = null, string? approvalHash = null, CancellationToken ct = default)
    {
        ToolDraftValues.Caller(context);
        ToolDraftValues.Resource(resource);
        ExecutionValues.Metadata(id, nameof(id), 128);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(authorizeAsync);
        var pinnedPolicyVersion = context.WritePolicyVersion is null
            ? null
            : ToolWritePolicy.ValidateVersion(context.WritePolicyVersion, nameof(context));
        ToolWritePolicy.ValidateVersionVerifierPairing(context, nameof(context));
        _ = ToolWritePolicy.BuildExemptToolSet(context.UntrustedInputExemptTools, UntrustedWritePolicy, nameof(context));
        if (context.Mode == ToolWriteMode.ReadOnly) throw new ToolExecutionException(ToolExecutionErrorKind.ReadOnly);
        ct.ThrowIfCancellationRequested();
        var draft = await store.LoadAsync(context.Tenant, context.User!, resource, id, ct).ConfigureAwait(false)
            ?? throw new ToolDraftException(ToolDraftFailure.NotFound);
        var arguments = ToolDraftValues.Arguments(draft);
        if (draft.Id != id || draft.Tenant != context.Tenant || draft.Actor != context.User || draft.Resource != resource)
            throw new ToolDraftException(ToolDraftFailure.WrongContext);
        if (approvalHash is not null && approvalHash != draft.ApprovalHash) throw new ToolDraftException(ToolDraftFailure.Changed);
        var clock = timeProvider ?? TimeProvider.System;
        var held = draft.Guard.Held || (OnInjection == InjectionResponse.WarnAndHoldWrites && draft.Guard.InjectionDetected)
            || (GuardFailure == GuardFailureMode.Suspicious && draft.Guard.GuardFailed)
            || (UntrustedWritePolicy == UntrustedDataWritePolicy.HoldWrites && context.UntrustedInput);
        var samePolicy = draft.Guard.PolicyHash == ToolDraftValues.PolicyHash(this, context);
        var matches = Entries.Where(tool => tool.Function.Name == draft.Tool).ToArray();
        if (matches.Length != 1 || !matches[0].Writes || !matches[0].Trusted || JournalOf(matches[0].Function) is not { } journal)
            throw new ToolDraftException(ToolDraftFailure.Unsupported);
        if (!journal.AcceptsDraft(draft) || ToolDraftValues.SchemaHash(journal) != draft.SchemaHash
            || !ToolArguments.IsValid(journal, new FunctionCallContent("draft", journal.Name, arguments)))
            throw new ToolDraftException(ToolDraftFailure.WrongTool);
        await authorizeAsync(new(context, resource, id, draft.Tool, draft.Version) { Operation = ToolDraftOperation.Execute }, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var effectiveLogger = logger ?? NullLogger.Instance;
        Exception? refusal = held ? new ToolDraftException(ToolDraftFailure.Held)
            : clock.GetUtcNow() >= draft.ExpiresAt ? new ToolDraftException(ToolDraftFailure.Expired)
            : !samePolicy ? new ToolDraftException(ToolDraftFailure.WrongTool)
            : null;
        var policyCheck = System.Diagnostics.Stopwatch.GetTimestamp();
        var policyChanged = false;
        if (refusal is null && context.WritePolicyVerifierAsync is { } verifyPolicy)
        {
            refusal = await DraftPolicyRefusalAsync(verifyPolicy, context, pinnedPolicyVersion, draft, effectiveLogger, ct).ConfigureAwait(false);
            policyChanged = refusal is not null;
        }

        // The approval no longer allows a new write, but one that it had started still needs an answer how it ended.
        var onlyStarted = refusal is not null;
        if (refusal is not null && await journal.GetDraftStateAsync(draft, ct).ConfigureAwait(false) is null)
        {
            if (policyChanged)
            {
                LogWriteHeld(effectiveLogger, draft.Tool, context.Tenant, WritePolicyChangedAuditError);
                await RecordDraftPolicyHeldAuditAsync(audit, effectiveLogger, context, draft, policyCheck).ConfigureAwait(false);
            }

            throw refusal;
        }

        // Authorization and the verifier may have waited, and meanwhile another session may have rejected or replaced the draft.
        var startable = store as IStartableToolDraftStore;
        if (startable is not null
            ? !await startable.TryStartExecutionAsync(draft, ct).ConfigureAwait(false)
            : await store.LoadAsync(context.Tenant, context.User!, resource, id, ct).ConfigureAwait(false) != draft)
        {
            throw new ToolDraftException(ToolDraftFailure.NotFound);
        }

        // skipPolicyVerifier: ExecuteDraftAsync checked the policy above and throws an exception (it never returns the WritePolicyChangedMessage text as a success).
        var caller = onlyStarted ? context with { ResumesStartedCall = true, UntrustedInput = false } : context;
        var execution = new ExecuteDraftFunction(journal, caller, draft, clock);
        var function = new ContextualFunction(this, execution, true, true,
            new InjectionState(), caller, audit, effectiveLogger, pinnedPolicyVersion: pinnedPolicyVersion, skipPolicyVerifier: true);
        try
        {
            return await function.InvokeAsync(arguments, ct).ConfigureAwait(false);
        }
        finally
        {
            if (startable is not null)
            {
                await EndDraftAsync(startable, draft, execution.Claimed, effectiveLogger).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Ends a start, or takes it back when it certainly wrote nothing. A failure leaves the draft started: it can be executed again, but not rejected.</summary>
    private static async Task EndDraftAsync(IStartableToolDraftStore store, ToolDraft draft, bool claimed, ILogger logger)
    {
        try
        {
            using var limit = new CancellationTokenSource(JournaledAIFunction.FinalizeTimeout);
            var ending = claimed ? store.FinishExecutionAsync(draft, limit.Token) : store.ReleaseExecutionAsync(draft, limit.Token);
            await ending.AsTask().WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogDraftEndFailed(logger, draft.Tool, draft.Tenant, LoggedException.From(ex));
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The execution of a draft of tool {Tool} ({Tenant}) has ended, but its store still treats it as running")]
    private static partial void LogDraftEndFailed(ILogger logger, string tool, string tenant, LoggedException exception);

    /// <summary>Why the current write policy does not allow the draft; null when it does.</summary>
    private static async ValueTask<Exception?> DraftPolicyRefusalAsync(
        Func<ToolContext, CancellationToken, ValueTask<ToolWritePolicySnapshot?>> verifier,
        ToolContext context,
        string? pinnedPolicyVersion,
        ToolDraft draft,
        ILogger logger,
        CancellationToken ct)
    {
        ToolWritePolicySnapshot? current;
        try
        {
            current = await verifier(context, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogWritePolicyVerifierFailed(logger, draft.Tool, context.Tenant, LoggedException.From(ex));
            return new ToolDraftException(ToolDraftFailure.Held);
        }

        return current is { Mode: ToolWriteMode.ReadOnly } ? new ToolExecutionException(ToolExecutionErrorKind.ReadOnly)
            : current is null
                || (context.Mode == ToolWriteMode.AutoExecute && current.Mode != ToolWriteMode.AutoExecute)
                || (pinnedPolicyVersion is not null && !string.Equals(current.Version, pinnedPolicyVersion, StringComparison.Ordinal))
                ? new ToolDraftException(ToolDraftFailure.Held)
                : null;
    }

    private static async ValueTask RecordDraftPolicyHeldAuditAsync(
        IToolAuditSink? audit,
        ILogger logger,
        ToolContext context,
        ToolDraft draft,
        long started)
    {
        if (audit is null)
        {
            return;
        }

        var record = new ToolAuditRecord(
            draft.Tool,
            Writes: true,
            context.Tenant,
            context.User,
            context.Mode,
            draft.ArgumentsJson,
            Result: null,
            Success: false,
            Error: WritePolicyChangedAuditError,
            System.Diagnostics.Stopwatch.GetElapsedTime(started),
            DateTimeOffset.UtcNow)
        {
            AiOperation = AiOperationScope.Current,
        };

        try
        {
            await audit.RecordAsync(record, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogAuditFailed(logger, record.Tool, record.Tenant, LoggedException.From(ex));
        }
    }

    /// <summary>
    /// Server-side undo of a previously executed draft from the application's trusted store (<see cref="IToolDraftStore"/>).
    /// Always checks the identity of the tenant, user and resource anew and calls <paramref name="authorizeAsync"/>
    /// with <see cref="ToolDraftOperation.Undo"/> before reaching for the <c>WithJournal</c> compensation journal.
    /// Neither the expiry of the draft approval window (<see cref="ToolDraft.ExpiresAt"/>) nor a later change of the guard policy
    /// blocks undoing a write that was already executed; the journal's result retention decides whether compensation is available.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolDrafts)]
    public async Task<object?> UndoDraftAsync(
        string id,
        ToolContext context,
        ToolDraftResource resource,
        IToolDraftStore store,
        Func<ToolDraftAuthorization, CancellationToken, ValueTask> authorizeAsync,
        IToolAuditSink? audit = null,
        CancellationToken ct = default)
    {
        ToolDraftValues.Caller(context);
        ToolDraftValues.Resource(resource);
        ExecutionValues.Metadata(id, nameof(id), 128);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(authorizeAsync);
        if (context.Mode == ToolWriteMode.ReadOnly) throw new ToolExecutionException(ToolExecutionErrorKind.ReadOnly);
        ct.ThrowIfCancellationRequested();

        var draft = await store.LoadAsync(context.Tenant, context.User!, resource, id, ct).ConfigureAwait(false)
            ?? throw new ToolDraftException(ToolDraftFailure.NotFound);
        _ = ToolDraftValues.Arguments(draft);
        if (draft.Id != id || draft.Tenant != context.Tenant || draft.Actor != context.User || draft.Resource != resource)
            throw new ToolDraftException(ToolDraftFailure.WrongContext);

        var matches = Entries.Where(tool => tool.Function.Name == draft.Tool).ToArray();
        if (matches.Length != 1 || !matches[0].Writes || !matches[0].Trusted || JournalOf(matches[0].Function) is not { } journal)
            throw new ToolDraftException(ToolDraftFailure.Unsupported);
        if (!journal.AcceptsDraft(draft))
            throw new ToolDraftException(ToolDraftFailure.WrongTool);

        await authorizeAsync(new(context, resource, id, draft.Tool, draft.Version) { Operation = ToolDraftOperation.Undo }, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return await journal.UndoDraftAsync(context, draft, audit, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Execution state of a draft in the journal of a <c>WithJournal</c> tool, for rebuilding draft cards after a circuit is restored or after
    /// a restart: <c>null</c> when the journal does not know the step (the draft was not executed or the history was deleted). Only reads
    /// metadata, without arguments and results; checks that the draft belongs to the tenant and user from <paramref name="context"/>.
    /// An argument hash in the journal that differs from the draft ends with <see cref="ToolExecutionException"/> with
    /// <see cref="ToolExecutionErrorKind.Conflict"/>.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolDrafts)]
    public async Task<ToolExecutionState?> GetDraftExecutionStateAsync(ToolDraft draft, ToolContext context, CancellationToken ct = default)
    {
        ToolDraftValues.Caller(context);
        _ = ToolDraftValues.Arguments(draft);
        if (draft.Tenant != context.Tenant || draft.Actor != context.User)
            throw new ToolDraftException(ToolDraftFailure.WrongContext);
        var matches = Entries.Where(tool => tool.Function.Name == draft.Tool).ToArray();
        if (matches.Length != 1 || !matches[0].Writes || !matches[0].Trusted || JournalOf(matches[0].Function) is not { } journal)
            throw new ToolDraftException(ToolDraftFailure.Unsupported);
        if (!journal.AcceptsDraft(draft))
            throw new ToolDraftException(ToolDraftFailure.WrongTool);
        return await journal.GetDraftStateAsync(draft, ct).ConfigureAwait(false);
    }

    /// <summary>Checks whether a writing tool registered in this catalog supports the <see cref="UndoDraftAsync"/> compensation.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolDrafts)]
    public bool SupportsDraftUndo(string toolName) =>
        !string.IsNullOrWhiteSpace(toolName)
        && Entries.Any(t => t.Writes
            && t.Trusted
            && string.Equals(t.Function.Name, toolName, StringComparison.Ordinal)
            && JournalOf(t.Function) is { SupportsUndo: true });

    /// <summary>
    /// The journaled tool registered directly in this toolbox, also behind the pinned declaration of a sealed catalog. The hashes of a draft
    /// come from the registered tool, so a tool whose declaration changed after sealing is not accepted.
    /// </summary>
    private static JournaledAIFunction? JournalOf(AIFunction function) => function switch
    {
        JournaledAIFunction journal => journal,
        CatalogFunction { Registered: JournaledAIFunction journal } pinned when journal.Name == pinned.Name
            && ToolDraftValues.SchemaHash(journal) == ToolDraftValues.SchemaHash(pinned) => journal,
        _ => null,
    };

    private sealed class SessionWriteFunction(AIFunction declaration, JournaledAIFunction journal, ToolDraftSession session, bool preparing)
        : DelegatingAIFunction(declaration)
    {
        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return preparing ? session.CaptureAsync(journal, arguments, cancellationToken) : session.ExecuteAutoAsync(journal, arguments, cancellationToken);
        }
    }

    private sealed class DraftObservedFunction(AIFunction inner, ToolDraftSession session) : DelegatingAIFunction(inner)
    {
        public override object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType == typeof(IToolDraftObserver) ? session.Observer : base.GetService(serviceType, serviceKey);

        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            using var invocation = session.EnterInvocation();
            session.Injection.JoinTurn(arguments);
            return await base.InvokeCoreAsync(arguments, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class ExecuteDraftFunction(JournaledAIFunction journal, ToolContext caller, ToolDraft draft, TimeProvider clock) : DelegatingAIFunction(journal)
    {
        /// <summary>False means that this execution certainly did not write.</summary>
        internal bool Claimed { get; private set; }

        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            try
            {
                return await journal.InvokeDraftAsync(caller, draft, arguments, clock, cancellationToken, _ => Claimed = true).ConfigureAwait(false);
            }
            catch (ToolExecutionException ex) when (ex.Kind == ToolExecutionErrorKind.InProgress)
            {
                Claimed = false;   // the claim belongs to another execution, which ends its own start
                throw;
            }
        }
    }
}
