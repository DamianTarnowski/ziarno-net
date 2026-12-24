using System.Globalization;

namespace Ziarno;

/// <summary>
/// Prices copied into the configuration that the provider has changed or will change within 90 days: the application start logs a warning,
/// because an explicit <c>Pricing</c> wins over the catalog, and without a <c>Changes</c> entry costs and budgets use the old rate. The warning
/// concerns only a copy of the price from <see cref="KnownModelPricing"/> from before the change, or a copy of the global price at a model in a
/// region with a price of its own; a custom, negotiated or already corrected rate gives nothing.
/// </summary>
internal static class PricingDrift
{
    private const int WarningDays = 90;

    private static readonly (string Name, Func<ModelPricing, decimal?> Get)[] Rates =
    [
        (nameof(ModelPricing.InputPerMillion), p => p.InputPerMillion),
        (nameof(ModelPricing.CachedInputPerMillion), p => p.CachedInputPerMillion),
        (nameof(ModelPricing.CacheWriteInputPerMillion), p => p.CacheWriteInputPerMillion),
        (nameof(ModelPricing.OutputPerMillion), p => p.OutputPerMillion),
        (nameof(ModelPricing.AudioInputPerMillion), p => p.AudioInputPerMillion),
        (nameof(ModelPricing.AudioOutputPerMillion), p => p.AudioOutputPerMillion),
    ];

    /// <summary>The rate to compare; 0 and a missing rate mean the same: "the provider does not charge for it".</summary>
    private static decimal? Rate((string Name, Func<ModelPricing, decimal?> Get) rate, ModelPricing pricing) => rate.Get(pricing) is { } value and not 0 ? value : null;

    public static IEnumerable<string> Warnings(ZiarnoOptions options, DateTimeOffset now)
    {
        var used = options.Models.Select(m => (Alias: m.Key, m.Value.Provider, m.Value.Model, m.Value.Residency, m.Value.Local, m.Value.Pricing))
            .Concat(options.Embeddings.Select(e => (Alias: e.Key, e.Value.Provider, e.Value.Model, e.Value.Residency, e.Value.Local, e.Value.Pricing)));
        foreach (var (alias, provider, configured, residency, local, pricing) in used)
        {
            if (local || pricing is null || string.IsNullOrWhiteSpace(configured) || string.IsNullOrWhiteSpace(provider)
                || !options.Providers.TryGetValue(provider, out var settings))
            {
                continue;
            }

            var model = ZiarnoCatalog.MapRetired(options, configured, []);
            if (!KnownModelPricing.TryGet(settings.Type, model, ZiarnoCatalog.EffectivePricingResidency(settings, residency), out var known)
                || !string.Equals(known.Pricing.Currency, pricing.Currency, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // The base ID, because the name of an Azure deployment may end with "-eu", and that suffix gives the regional price again.
            if (known.Residency is { } region
                && KnownModelPricing.TryGet(settings.Type, KnownModelPricing.NormalizeModelId(model).BaseModelId, out var global) && global.Residency is null
                && IsCopy(pricing.At(now), global.Pricing.At(now)) && Different(pricing.At(now), known.Pricing.At(now)) is { Length: > 0 } rates)
            {
                yield return $"Model '{alias}' ({model}) runs in the region {region}, and Pricing in the configuration has the global rate: {rates}. "
                    + "Correct Pricing; otherwise costs and budgets are too low.";
            }
            else if (Stale(pricing, known.Pricing, now) is { } stale)
            {
                var date = stale.From.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
                yield return $"Model '{alias}' ({model}): the provider {(stale.From > now ? "changes" : "changed")} the price on {date}, and Pricing "
                    + $"in the configuration has the old rate: {stale.Rates}. Add Pricing:Changes with this EffectiveFrom; otherwise costs and budgets use the old price.";
            }
        }
    }

    private static (DateTimeOffset From, string Rates)? Stale(ModelPricing configured, ModelPricing known, DateTimeOffset now)
    {
        foreach (var from in (known.Changes ?? []).Select(c => c.EffectiveFrom).OfType<DateTimeOffset>().Where(d => d <= now.AddDays(WarningDays)).Order())
        {
            var (ours, theirs, oursAfter, theirsAfter) = (configured.At(from.AddTicks(-1)), known.At(from.AddTicks(-1)), configured.At(from), known.At(from));
            if (!IsCopy(ours, theirs))
            {
                continue;
            }

            var stale = Rates.Where(r => Rate(r, theirs) != Rate(r, theirsAfter) && Rate(r, ours) == Rate(r, theirs) && Rate(r, oursAfter) == Rate(r, ours))
                .Select(r => $"{r.Name} {Text(Rate(r, theirs))} → {Text(Rate(r, theirsAfter))}").ToList();
            if (stale.Count > 0)
            {
                return (from, string.Join(", ", stale));
            }
        }

        return null;
    }

    private static string Different(ModelPricing ours, ModelPricing theirs) => string.Join(", ", Rates
        .Where(r => Rate(r, ours) is not null && Rate(r, ours) != Rate(r, theirs)).Select(r => $"{r.Name} {Text(Rate(r, ours))} → {Text(Rate(r, theirs))}"));

    /// <summary>Every configured rate equals the provider's price; omitted ones (null) do not matter, but the input rate must match.</summary>
    private static bool IsCopy(ModelPricing ours, ModelPricing theirs) =>
        ours.InputPerMillion == theirs.InputPerMillion && ours.InputPerMillion > 0
        && Rates.All(r => Rate(r, ours) is null || Rate(r, ours) == Rate(r, theirs));

    private static string Text(decimal? rate) => rate?.ToString("0.####", CultureInfo.InvariantCulture) ?? "none";
}
