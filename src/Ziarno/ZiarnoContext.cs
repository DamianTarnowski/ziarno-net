using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Ziarno.Budgets;

namespace Ziarno;

/// <summary>
/// Flow context for background work. In an HTTP request, middleware sets through AsyncLocal who pays
/// (<see cref="LlmBudget.For"/>) and which decision model the tenant selected. A job in a queue, in Hangfire, in a <c>Channel</c> or in
/// a worker does not inherit these values: its cost then goes without a tenant and without a budget, and decisions go to the default
/// model instead of the one the tenant selected (for example outside the EU). Store the record in the job payload (plain JSON) and
/// restore it in the worker:
/// <code>
/// // in the request, together with the job
/// await queue.SendAsync(new ReadInvoice(documentId, ZiarnoContext.Capture()!));
/// // in the worker
/// using var _ = job.Context.Use();
/// </code>
/// A forgotten context shows up immediately with <see cref="BudgetOptions.RequireSubject"/>. A queue payload is untrusted data:
/// before <see cref="Use"/>, verify it against the stored job record and the application rule through <see cref="ZiarnoContextVerifier"/>.
/// Writing and reading: plain <c>System.Text.Json</c> (with reflection, <c>JsonSerializerOptions.Web</c> or a source-generated context with
/// <c>[JsonSerializable(typeof(ZiarnoContext))]</c>) without custom converters; the record holds only strings and <see cref="AiOperationContext"/>.
/// </summary>
/// <param name="Tenant">Tenant that pays for the calls (as in <see cref="BudgetSubject"/>); null means no payer.</param>
/// <param name="User">User (optional).</param>
/// <param name="DecisionModel">Decision model selected by the tenant (null: the default from the configuration).</param>
public sealed record ZiarnoContext(string? Tenant, string? User = null, string? DecisionModel = null)
{
    /// <summary>Application operation restored in the worker with the same identifier, parent and version.</summary>
    public AiOperationContext? AiOperation { get; init; }

    /// <summary>
    /// Optional cost scope (<see cref="BudgetSubject.Scope"/>, for example a case or an organization), restored together with the payer
    /// in <see cref="Use"/>. In queued jobs, verify it through the overload
    /// <see cref="ZiarnoContextVerifier.VerifyAsync(ZiarnoContext?, string, string?, string?, CancellationToken)"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Scope { get; init; }

    /// <summary>Decision model selection in the flow: storage shared by the decision model selection API and this record.</summary>
    internal static readonly AsyncLocal<string?> SelectedDecisionModel = new();

    /// <summary>Decision model selection in the current flow: a contract for the decision client package that avoids <c>InternalsVisibleTo</c>.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    public static string? CurrentDecisionModel
    {
        get => SelectedDecisionModel.Value;
        set => SelectedDecisionModel.Value = value;
    }

    /// <summary>
    /// Context of the current flow (for example in a request handler): payer (with an optional <see cref="Scope"/>), decision model
    /// selection and application operation, also when only the operation or only the model selection is set; null when the flow has none of the three.
    /// </summary>
    public static ZiarnoContext? Capture() =>
        (LlmBudget.Subject, SelectedDecisionModel.Value, AiOperationScope.Current) switch
        {
            (null, null, null) => null,
            var (payer, model, operation) => new ZiarnoContext(payer?.Tenant, payer?.User, model)
            {
                AiOperation = operation,
                Scope = payer?.Scope,
            },
        };

    /// <summary>
    /// Sets the payer (with an optional <see cref="Scope"/>) and the decision model until the end of the <c>using</c> block (in a worker,
    /// before the model calls). This is the full context of one tenant: a missing payer removes the earlier payer, a missing model gives the
    /// default model, and a missing operation removes the earlier operation. Values do not carry over from the previous tenant of the same
    /// flow.
    /// </summary>
    public IDisposable Use()
    {
        AiOperation?.Validate();
        var scope = string.IsNullOrWhiteSpace(Scope) ? null : Scope.Trim();
        var payer = LlmBudget.ForOrClear(
            string.IsNullOrWhiteSpace(Tenant)
                ? null
                : new BudgetSubject(Tenant.Trim(), User) { Scope = scope });
        var operation = AiOperationScope.Restore(AiOperation);
        var previous = SelectedDecisionModel.Value;
        SelectedDecisionModel.Value = string.IsNullOrWhiteSpace(DecisionModel) ? null : DecisionModel.Trim();
        return new Restore(payer, operation, previous);
    }

    /// <summary>Runs work in this context (for example the body of a queued job).</summary>
    public async Task RunAsync(Func<Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        using var _ = Use();
        await work().ConfigureAwait(false);
    }

    /// <summary>
    /// Returns a cold stream executed in this context: the factory and enumerator initialization, every step and the disposal.
    /// The caller's context is restored before an item is handed over and after an error. Merely obtaining or disposing an enumerator that
    /// was not started does not call the factory. The enumeration token goes to the factory and to the inner enumerator.
    /// </summary>
    /// <remarks>
    /// It does not capture ExecutionContext and does not change the exception policy. As in a plain await foreach, if a step and
    /// DisposeAsync both fail, the disposal exception is propagated. Any extra protection of the original error is up to the application.
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ContextStream)]
    public IAsyncEnumerable<T> RunStream<T>(Func<CancellationToken, IAsyncEnumerable<T>> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        return Enumerate();

        async IAsyncEnumerable<T> Enumerate([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            IAsyncEnumerator<T> inner;
            using (Use())
            {
                inner = factory(cancellationToken).GetAsyncEnumerator(cancellationToken);
            }

            try
            {
                while (true)
                {
                    bool more;
                    T current = default!;
                    using (Use())
                    {
                        more = await inner.MoveNextAsync().ConfigureAwait(false);
                        if (more) current = inner.Current;
                    }

                    if (!more) yield break;
                    yield return current;
                }
            }
            finally
            {
                using (Use())
                {
                    await inner.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    private sealed class Restore(IDisposable payer, AiOperationScope operation, string? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            SelectedDecisionModel.Value = previous;
            operation.Dispose();
            payer.Dispose();
        }
    }
}
