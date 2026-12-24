namespace Ziarno.Pipeline;

/// <summary>The order in which speech, image, video and voice tasks try their models.</summary>
internal static class ModelOrder
{
    /// <summary>
    /// Models without unconfigured ones, those with an open circuit breaker last. The breaker is read once per model: it can expire at any
    /// moment, and two readings could drop a model or list it twice. Without any configured model, the first one answers with the
    /// missing credentials error itself.
    /// </summary>
    public static List<T> Order<T>(this ModelHealth health, IEnumerable<T> candidates, Func<T, string> alias)
    {
        var all = candidates.ToList();
        var configured = all.Where(c => !health.IsNotConfigured(alias(c))).Select(c => (Model: c, Open: health.IsOpen(alias(c)))).ToList();
        return configured.Count == 0 ? [all[0]] : [.. configured.OrderBy(c => c.Open).Select(c => c.Model)];
    }
}
