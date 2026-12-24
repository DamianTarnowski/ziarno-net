using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace Ziarno.Budgets;

/// <summary>
/// Budget reservation and settlement shared by chat, embeddings, decision models and reranking: the same payer, the same payer
/// requirement and the same resilience of settlement, so that spending in the budget agrees with the usage records.
/// </summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public static partial class BudgetGuard
{
    /// <summary>
    /// Reserves the estimate before the call. Null means no payer or no pricing (the call proceeds without a budget). Without a payer and
    /// with <paramref name="requireSubject"/>, it throws instead of incurring a cost with no tenant. The token estimate is computed only
    /// when a reservation is made (with many tools it means walking through their schemas).
    /// </summary>
    public static ValueTask<BudgetReservation?> ReserveAsync(
        ILlmBudget budget, BudgetSubject? payer, bool requireSubject, string what, string task, string model, ModelPricing? pricing,
        Func<(long Input, long Output)> estimateTokens, CancellationToken cancellationToken) =>
        ReserveAsync(budget, payer, requireSubject, what, task, model, pricing, estimateTokens, 1m, cancellationToken);

    /// <summary>Reserves the token estimate multiplied by the mode multiplier (for example <see cref="ModelPricing.FastRate"/> for fast mode).</summary>
    public static async ValueTask<BudgetReservation?> ReserveAsync(
        ILlmBudget budget, BudgetSubject? payer, bool requireSubject, string what, string task, string model, ModelPricing? pricing,
        Func<(long Input, long Output)> estimateTokens, decimal multiplier, CancellationToken cancellationToken)
    {
        RequirePayer(payer, requireSubject, what);
        if (payer is null || pricing is null)
        {
            return null;
        }

        var (input, output) = estimateTokens();
        return await budget.ReserveAsync(new BudgetRequest(payer, task, model, pricing.Calculate(input, 0, output) * multiplier, pricing.Currency), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Reserves a fixed cost of a call (for example a reranker request); null means no payer.</summary>
    public static ValueTask<BudgetReservation?> ReserveAsync(
        ILlmBudget budget, BudgetSubject? payer, bool requireSubject, string what, string task, string model, decimal cost, string currency,
        CancellationToken cancellationToken) =>
        ReserveAsync(budget, payer, requireSubject, what, task, model, cost, currency, timeToLive: null, cancellationToken);

    /// <summary>Reserves a cost with its own time to live (for example background video generation); null means no payer.</summary>
    public static async ValueTask<BudgetReservation?> ReserveAsync(
        ILlmBudget budget, BudgetSubject? payer, bool requireSubject, string what, string task, string model, decimal cost, string currency,
        TimeSpan? timeToLive, CancellationToken cancellationToken)
    {
        RequirePayer(payer, requireSubject, what);
        return payer is null ? null
            : await budget.ReserveAsync(new BudgetRequest(payer, task, model, cost, currency) { TimeToLive = timeToLive }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Settles a reservation exactly once, without a cancellation token (also after a canceled call). A budget write error does not spoil
    /// the response, because the call succeeded and is paid for; the error goes to the log.
    /// </summary>
    public static async ValueTask SettleAsync(ILlmBudget budget, BudgetReservation reservation, decimal actual, ILogger? logger)
    {
        if (!reservation.TryClaimSettlement())
        {
            return;
        }

        try
        {
            await budget.SettleAsync(reservation, actual, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (logger is not null)
            {
                LogSettleFailed(logger, reservation.Request.Subject.Tenant, reservation.Request.Model, actual, LoggedException.From(ex));
            }
        }
    }

    /// <summary>
    /// Settles a durable reservation with an "exactly once" gate (<see cref="ILlmBudget.SettleDurableAsync"/>), without a cancellation token.
    /// Unlike in <see cref="SettleAsync"/>, a write error is not swallowed: the caller then does not write a usage record and can repeat the
    /// settlement (for example by collecting the video handle again). One caller settles a reservation object at a time: a second one gets
    /// <see cref="BudgetSettlement.AlreadySettled"/> while the first is still writing.
    /// </summary>
    public static async ValueTask<BudgetSettlement> SettleDurableAsync(ILlmBudget budget, BudgetReservation reservation, decimal actual)
    {
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(reservation);
        if (!reservation.TryClaimSettlement())
        {
            return BudgetSettlement.AlreadySettled;
        }

        try
        {
            return await budget.SettleDurableAsync(reservation, actual, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            reservation.ReleaseSettlementClaim();
            throw;
        }
    }

    internal static ValueTask<BudgetReservation?> ReserveModelAsync(
        ILlmBudget budget, BudgetSubject? payer, bool requireSubject, bool requirePricing, bool gatewayCost, string what, string task,
        string model, ModelPricing? pricing, Func<(long Input, long Output)> estimateTokens, decimal multiplier,
        ILogger logger, ref int warned, CancellationToken cancellationToken)
    {
        RequirePayer(payer, requireSubject, what);
        if (payer is null) return ValueTask.FromResult<BudgetReservation?>(null);

        if (pricing is not null)
        {
            return ReserveAsync(budget, payer, requireSubject, what, task, model, pricing, estimateTokens, multiplier, cancellationToken);
        }

        if (requirePricing)
            throw new LlmException(LlmErrorKind.InvalidRequest, $"Model {model} requires pricing for a budget reservation.")
            { ChatRecovery = ChatRecoveryMode.Stop };

        if (Interlocked.Exchange(ref warned, 1) == 0)
        {
            LogPricingMissing(logger, model);
        }
        // Without rates, the gateway's confirmed USD cost can still be settled after the response. An estimate still requires pricing.
        return gatewayCost
            ? ReserveUnknownAsync(budget, payer, task, model, "USD", cancellationToken)
            : ValueTask.FromResult<BudgetReservation?>(null);
    }

    private static async ValueTask<BudgetReservation?> ReserveUnknownAsync(
        ILlmBudget budget, BudgetSubject payer, string task, string model, string currency, CancellationToken cancellationToken) =>
        await budget.ReserveAsync(new BudgetRequest(payer, task, model, 0m, currency) { CostUnknown = true }, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Reservation of a voice conversation for the model that is to lead it; null without a payer. The cost is not known before a response, so the
    /// reservation is zero, and a budget in another currency refuses right away (<see cref="BudgetRequest.CostUnknown"/>). Transcription goes
    /// into the same total, so paid transcription in another currency is refused too.
    /// </summary>
    internal static async ValueTask<BudgetReservation?> ReserveVoiceAsync(
        ILlmBudget budget, BudgetSubject? payer, bool requireSubject, string what, string task, RealtimeModelRoute model, CancellationToken cancellationToken)
    {
        RequirePayer(payer, requireSubject, what);
        if (payer is null)
        {
            return null;
        }

        var currency = VoiceCurrency(task, model);
        try
        {
            return currency is null
                ? await budget.ReserveAsync(new BudgetRequest(payer, task, model.ModelAlias, 0m, "USD"), cancellationToken).ConfigureAwait(false)
                : await ReserveUnknownAsync(budget, payer, task, model.ModelAlias, currency, cancellationToken).ConfigureAwait(false);
        }
        catch (LlmException ex)
        {
            ex.FillModel(model.ModelAlias, model.Provider, model.ModelId);   // the error names the model
            throw;
        }
    }

    /// <summary>
    /// The currency in which a voice conversation costs, null when it is free. The budget and <c>MaxSessionCost</c> add the cost of the model and
    /// of transcription, so prices in two currencies are an error.
    /// </summary>
    internal static string? VoiceCurrency(string task, RealtimeModelRoute model)
    {
        var paid = VoiceCurrencies(model);
        if (paid.Count > 1)
        {
            throw new LlmException(LlmErrorKind.InvalidRequest,
                $"Voice task '{task}': the conversation model is priced in {paid[0]} and transcription in {paid[1]}. The cost of a " +
                "conversation is counted in one currency, so give both prices in the same one.", model.Provider, model.ModelId)
            { ModelAlias = model.ModelAlias, ChatRecovery = ChatRecoveryMode.Stop };
        }

        return paid.FirstOrDefault();
    }

    /// <summary>The currencies of what is paid in a voice conversation: the model, then transcription. A free price has no say.</summary>
    internal static IReadOnlyList<string> VoiceCurrencies(RealtimeModelRoute model) =>
        [.. new[] { model.Pricing, model.TranscriptionPricing }.OfType<ModelPricing>().Where(static price => !price.IsFreeVoice)
            .Select(static price => price.Currency).Distinct(StringComparer.OrdinalIgnoreCase)];

    [LoggerMessage(Level = LogLevel.Warning, Message = "Budget for model {Model}: no pricing, so cost reservation is unavailable.")]
    private static partial void LogPricingMissing(ILogger logger, string model);

    internal static void RequirePayer(BudgetSubject? payer, bool requireSubject, string what)
    {
        if (payer is null && requireSubject)
        {
            throw new InvalidOperationException(
                $"{what} has no payer, but the budget requires one (BudgetOptions.RequireSubject). In a background job, restore the request " +
                "context: using var _ = savedContext.Use() (ZiarnoContext.Capture() when scheduling it); outside a tenant (for example at " +
                "application startup) use an application payer: using var _ = LlmBudget.For(new BudgetSubject(\"application\")).");
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Budget: could not settle {Cost} for {Model}, tenant {Tenant}; check the counters")]
    private static partial void LogSettleFailed(ILogger logger, string tenant, string model, decimal cost, LoggedException exception);
}
