using System.Diagnostics.CodeAnalysis;
using Ziarno.Audit;

namespace Ziarno;

/// <summary>Why the context of a background job failed verification.</summary>
public enum ZiarnoContextRefusalCode
{
    /// <summary>The job payload has no context (null): the job was queued without <see cref="ZiarnoContext.Capture"/> or is damaged.</summary>
    Missing,

    /// <summary>The payer (tenant, <see cref="ZiarnoContext.Tenant"/>) in the payload differs from the trusted job record.</summary>
    TenantMismatch,

    /// <summary>The person (<see cref="ZiarnoContext.User"/>) in the payload differs from the trusted job record.</summary>
    UserMismatch,

    /// <summary>The application rule refused (for example a deleted account, a person removed from the tenant, a blocked tenant); the reason is in the text.</summary>
    Denied,

    /// <summary>The cost scope (<see cref="ZiarnoContext.Scope"/>) in the payload differs from the trusted job record.</summary>
    ScopeMismatch,
}

/// <summary>Refusal of a job context: a machine-readable code and a reason (from Ziarno or from the application rule).</summary>
/// <param name="Code">Refusal code, for the application's own message and for the queue's decision (a refusal is a result, not an error to retry).</param>
/// <param name="Reason">Description for the job log; for <see cref="ZiarnoContextRefusalCode.Denied"/>, the text from the application rule.</param>
public sealed record ZiarnoContextRefusal(ZiarnoContextRefusalCode Code, string Reason);

/// <summary>
/// Result of verifying the context of a background job: a verified context for <see cref="ZiarnoContext.Use"/> or a refusal with a code.
/// A refusal is a result, not an exception: a job queue would treat an exception as a transient error to retry.
/// </summary>
public sealed class ZiarnoContextVerification
{
    private ZiarnoContextVerification(ZiarnoContext? context, ZiarnoContextRefusal? refusal, AiAuditContext? actor = null)
    {
        Context = context;
        Refusal = refusal;
        Actor = actor;
    }

    internal AiAuditContext? Actor { get; }

    /// <summary>The context to enter (<c>using var _ = result.Context.Use();</c>); null means a refusal.</summary>
    public ZiarnoContext? Context { get; }

    /// <summary>Refusal with a code and a reason; null means the context was verified.</summary>
    public ZiarnoContextRefusal? Refusal { get; }

    /// <summary>Whether the context passed verification (<see cref="Context"/> is then not null).</summary>
    [MemberNotNullWhen(true, nameof(Context))]
    [MemberNotNullWhen(false, nameof(Refusal))]
    public bool IsVerified
    {
        get
        {
            if (Context is not null)
            {
                return true;
            }

            // A result always has one of the two (private constructor); the throwing branch exists only for null analysis.
            return Refusal is null ? throw new InvalidOperationException("Verification result without a context and without a refusal.") : false;
        }
    }

    /// <summary>
    /// A context accepted by the application rule. The rule may return a context changed in the fields that the server determines (for example
    /// <see cref="ZiarnoContext.DecisionModel"/> from the tenant's current settings instead of the payload), but not the payer or the person:
    /// <see cref="ZiarnoContextVerifier"/> checks them once more.
    /// </summary>
    public static ZiarnoContextVerification Verified(ZiarnoContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new(context, null);
    }

    /// <summary>The context and the current identity from the application's trusted directory, after the right to execute the step was checked.</summary>
    internal static ZiarnoContextVerification VerifiedWithActor(ZiarnoContext context, AiAuditContext actor)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(actor);
        if (!AiAuditContext.IsLabel(actor.User) || (context.Tenant, context.User, context.Scope) != (actor.Tenant, actor.User, actor.Scope))
            throw new ArgumentException("The actor must be the same person in the same tenant and scope.", nameof(actor));
        return new(context, null, actor);
    }

    /// <summary>Refusal by the application rule with a reason (for example "the person no longer belongs to the tenant").</summary>
    public static ZiarnoContextVerification Denied(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(null, new ZiarnoContextRefusal(ZiarnoContextRefusalCode.Denied, reason));
    }

    internal static ZiarnoContextVerification Refused(ZiarnoContextRefusalCode code, string reason) =>
        new(null, new ZiarnoContextRefusal(code, reason));
}

/// <summary>
/// Verifies the context of a background job before it is entered: "check first, then act" in one place.
/// When queuing, the application stores <see cref="ZiarnoContext.Capture"/> in the job payload; in the handler it calls
/// <see cref="VerifyAsync(ZiarnoContext?, string, string?, CancellationToken)"/> with the payer and the person from the trusted job record
/// (the queue row, not the payload), and only a verified context is set through <see cref="ZiarnoContext.Use"/>:
/// <code>
/// var check = await verifier.VerifyAsync(payload.Context, job.Tenant, job.RequestedById, ct);
/// if (!check.IsVerified) return Result.Failure(check.Refusal.Reason);   // refusal: no retry
/// using var _ = check.Context.Use();
/// </code>
/// Order: first the comparison with the job record (the payload is untrusted data and may be forged), then the application rule
/// (<c>AddContextVerifier</c>: the person's membership in the tenant, a blocked tenant, a deleted account). Ziarno does not know the
/// application's permissions; it enforces the order and gives one place for the rule. Without a rule, only the comparison runs.
/// </summary>
public sealed class ZiarnoContextVerifier
{
    private readonly Func<ZiarnoContext, CancellationToken, ValueTask<ZiarnoContextVerification>>? _rule;

    /// <summary>
    /// Verifier with an application rule (null: only the comparison with the job record). The rule receives a context that already matches the
    /// job record and returns <see cref="ZiarnoContextVerification.Verified"/> (the same context or one with fields set by the server) or
    /// <see cref="ZiarnoContextVerification.Denied"/>. An exception or cancellation in the rule reaches the caller (a transient error that
    /// the queue retries); it is not a refusal.
    /// </summary>
    public ZiarnoContextVerifier(Func<ZiarnoContext, CancellationToken, ValueTask<ZiarnoContextVerification>>? rule = null) => _rule = rule;

    /// <summary>
    /// Verifies the context from the job payload against the trusted job record. The comparison is exact (ordinal, case-sensitive, without
    /// trimming): <paramref name="expectedTenant"/> with <see cref="ZiarnoContext.Tenant"/> and <paramref name="expectedUser"/>
    /// with <see cref="ZiarnoContext.User"/>. The payer is required (an AI job without a payer in the job record is a program error:
    /// <see cref="ArgumentException"/>, not a refusal). The person may be null, and null equals only null: a job without a person rejects
    /// a payload with a person and vice versa, and empty text is not null. <see cref="ZiarnoContext.DecisionModel"/> and <see cref="ZiarnoContext.AiOperation"/> come
    /// from the payload (untrusted data): let the rule determine the decision model from the tenant's settings; the operation is checked by
    /// <see cref="ZiarnoContext.Use"/> anyway (lengths, control characters). The context is not set; after a successful verification the caller calls <c>Use()</c>.
    /// </summary>
    /// <param name="captured">Context from the job payload (<see cref="ZiarnoContext.Capture"/> at queuing time); null gives the refusal <see cref="ZiarnoContextRefusalCode.Missing"/>.</param>
    /// <param name="expectedTenant">Payer from the job record (the tenant in which the job was queued); not empty.</param>
    /// <param name="expectedUser">Person from the job record (who queued the job); null for a system job without a person.</param>
    /// <param name="cancellationToken">Cancellation passed to the application rule.</param>
    /// <remarks>
    /// This overload does not compare <see cref="ZiarnoContext.Scope"/> from the queue payload. If you use a scoped budget
    /// (<see cref="Budgets.CompositeLlmBudget"/> with <see cref="Budgets.BudgetTier.ForScope"/>), call the overload
    /// with <c>expectedScope</c> or set a trusted <see cref="ZiarnoContext.Scope"/> in the application rule.
    /// </remarks>
    public ValueTask<ZiarnoContextVerification> VerifyAsync(
        ZiarnoContext? captured, string expectedTenant, string? expectedUser, CancellationToken cancellationToken = default) =>
        VerifyCoreAsync(captured, expectedTenant, expectedUser, verifyScope: false, expectedScope: null, cancellationToken);

    /// <summary>
    /// Verifies the context from the job payload against the trusted job record, including the cost scope
    /// (<see cref="ZiarnoContext.Scope"/>). The comparison is exact (ordinal, without trimming):
    /// <see langword="null"/> equals only <see langword="null"/> (an empty string is not <see langword="null"/>),
    /// and the application rule cannot replace the tenant, the person or the scope.
    /// </summary>
    /// <param name="captured">Context from the job payload (<see cref="ZiarnoContext.Capture"/> at queuing time).</param>
    /// <param name="expectedTenant">Payer from the trusted job record; not empty.</param>
    /// <param name="expectedUser">Person from the trusted job record (or <see langword="null"/>).</param>
    /// <param name="expectedScope">Cost scope from the trusted job record (for example a case or an organization, or <see langword="null"/>).</param>
    /// <param name="cancellationToken">Cancellation passed to the application rule.</param>
    public ValueTask<ZiarnoContextVerification> VerifyAsync(
        ZiarnoContext? captured, string expectedTenant, string? expectedUser, string? expectedScope, CancellationToken cancellationToken = default) =>
        VerifyCoreAsync(captured, expectedTenant, expectedUser, verifyScope: true, expectedScope, cancellationToken);

    private async ValueTask<ZiarnoContextVerification> VerifyCoreAsync(
        ZiarnoContext? captured,
        string expectedTenant,
        string? expectedUser,
        bool verifyScope,
        string? expectedScope,
        CancellationToken cancellationToken)
    {
        // An empty payer in the trusted record would let a payload without a payer through (null == null); tenant isolation must not depend on that.
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedTenant);
        if (captured is null)
        {
            return ZiarnoContextVerification.Refused(ZiarnoContextRefusalCode.Missing, "The job payload has no AI context (ZiarnoContext).");
        }

        if (!string.Equals(captured.Tenant, expectedTenant, StringComparison.Ordinal))
        {
            return ZiarnoContextVerification.Refused(ZiarnoContextRefusalCode.TenantMismatch, "The payer in the job payload differs from the job record.");
        }

        if (!string.Equals(captured.User, expectedUser, StringComparison.Ordinal))
        {
            return ZiarnoContextVerification.Refused(ZiarnoContextRefusalCode.UserMismatch, "The person in the job payload differs from the job record.");
        }

        if (verifyScope && !string.Equals(captured.Scope, expectedScope, StringComparison.Ordinal))
        {
            return ZiarnoContextVerification.Refused(ZiarnoContextRefusalCode.ScopeMismatch, "The cost scope (Scope) in the job payload differs from the job record.");
        }

        if (_rule is null)
        {
            return ZiarnoContextVerification.Verified(captured);
        }

        var result = await _rule(captured, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The context verification rule returned null instead of a result (Verified or Denied).");
        if (result.Context is { } verified
            && (!string.Equals(verified.Tenant, expectedTenant, StringComparison.Ordinal)
                || !string.Equals(verified.User, expectedUser, StringComparison.Ordinal)
                || (verifyScope && !string.Equals(verified.Scope, expectedScope, StringComparison.Ordinal))))
        {
            // A program error, not a refusal: the rule cannot move a job to another payer, person or scope.
            throw new InvalidOperationException("The context verification rule changed the payer, the person or the scope; it may change only the fields determined by the server.");
        }

        return result;
    }
}
