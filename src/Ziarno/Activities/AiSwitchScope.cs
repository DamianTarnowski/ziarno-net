using System.Diagnostics.CodeAnalysis;
using Ziarno.Audit;
using Ziarno.Budgets;

namespace Ziarno.Activities;

/// <summary>Scope of an AI switch rule, or the verified identity of one operation.</summary>
[Experimental(ZiarnoDiagnostics.Activities)]
public sealed record AiSwitchScope(string? Tenant = null, string? Module = null, string? Function = null,
    string? Agent = null, string? Role = null, string? Team = null, string? Category = null)
{
    public string? Tenant { get; } = Label(Tenant, nameof(Tenant));
    public string? Module { get; } = Label(Module, nameof(Module));
    public string? Function { get; } = Label(Function, nameof(Function));
    public string? Agent { get; } = Label(Agent, nameof(Agent));
    public string? Role { get; } = Label(Role, nameof(Role));
    public string? Team { get; } = Label(Team, nameof(Team));
    public string? Category { get; } = Label(Category, nameof(Category));

    /// <summary>Roles applied for admission, taken from the current actor context.</summary>
    public IReadOnlyList<string>? Roles { get; private init; }

    private sealed record RuntimeScope(AiSwitchScope Target, BudgetSubject Payer, string Operation);

    /// <summary>
    /// The application provides a scope established after authentication. The scope must match the current person,
    /// tenant, role and operation. A worker must supply current permissions before it resumes work.
    /// </summary>
    public IDisposable Use()
    {
        if (Tenant is null || Module is null || Function is null || Team is null || Category is null
            || LlmBudget.Subject is not { User.Length: > 0 } payer || payer.Tenant != Tenant
            || AiAuditContext.For(Tenant, payer.User, payer.Scope) is not { } actor
            || actor.Role != Role || actor.Team != Team || Role is null && actor.Roles is not { Count: > 0 }
            || AiOperationScope.Current is not { } operation || operation.Name != Function)
            throw new ArgumentException("The AI switch requires a verified identity and operation scope.");

        return AiAuditAmbient<RuntimeScope>.Use(new(this with { Roles = actor.Roles }, payer, operation.Id));
    }

    /// <summary>
    /// Checks admission before work is marked as sent. Uses the whole set of roles from
    /// <see cref="Use"/>, the same as the model transport. Returns null when the context has been lost.
    /// Hold the obtained admission until the protected action ends.
    /// </summary>
    public static ValueTask<IAsyncDisposable?> TryEnterCurrentAsync(IAiSwitchGate gate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(gate);
        cancellationToken.ThrowIfCancellationRequested();
        return Current is { } scope
            ? gate.TryEnterAsync(scope, cancellationToken)
            : ValueTask.FromResult<IAsyncDisposable?>(null);
    }

    internal static AiSwitchScope? Current
    {
        get
        {
            var active = AiAuditAmbient<RuntimeScope>.Current;
            if (active is null || active.Payer != LlmBudget.Subject || active.Operation != AiOperationScope.Current?.Id)
                return null;
            return active.Target.MatchesActor(active.Payer.Tenant, active.Payer.User, active.Payer.Scope) ? active.Target : null;
        }
    }

    internal static AiSwitchScope? ForAgentStep(ZiarnoContext context, string task)
    {
        if (AiAuditAmbient<RuntimeScope>.Current is not { } active
            || active.Target.Agent != task
            || (active.Payer.Tenant, active.Payer.User, active.Payer.Scope) != (context.Tenant, context.User, context.Scope)
            || !active.Target.MatchesActor(context.Tenant, context.User, context.Scope))
            return null;

        return active.Target;
    }

    private bool MatchesActor(string? tenant, string? user, string? scope) =>
        AiAuditContext.For(tenant, user, scope) is { } actor && actor.Role == Role && actor.Team == Team
        && (Roles is null ? actor.Roles is null : actor.Roles is not null && Roles.SequenceEqual(actor.Roles, StringComparer.Ordinal));

    internal static LlmException Refused() =>
        new(LlmErrorKind.Unauthorized, "The AI switch paused the operation before its next effect.")
        { IsAiSwitchPaused = true, ChatRecovery = ChatRecoveryMode.Stop };

    private static string? Label(string? value, string parameter)
    {
        if (value is not null && (value.Length is < 1 or > 128 || !AiAuditContext.IsLabel(value)))
            throw new ArgumentException("A scope identifier must have 1 to 128 characters and no control characters.", parameter);
        return value;
    }
}

/// <summary>Store of admissions for the next AI effect, shared by all API replicas.</summary>
[Experimental(ZiarnoDiagnostics.Activities)]
public interface IAiSwitchGate
{
    /// <summary>
    /// Returns an admission that is valid until the effect ends. Null means refusal. A store without fresh state refuses.
    /// </summary>
    ValueTask<IAsyncDisposable?> TryEnterAsync(AiSwitchScope target, CancellationToken cancellationToken = default);
}
