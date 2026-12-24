using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Ziarno.Budgets;

/// <summary>
/// The budget options of the container: the registered object, or <c>Configure&lt;BudgetOptions&gt;</c>. AddZiarno does not register
/// <see cref="BudgetOptions"/> itself, because a later <c>TryAddSingleton</c> of the application would then be skipped without a word together with
/// <see cref="BudgetOptions.RequireSubject"/>. The same file is linked into the packages that count costs outside chat.
/// </summary>
internal static class BudgetOptionsSource
{
    public static BudgetOptions? Get(IServiceProvider services) =>
        services.GetService<BudgetOptions>() ?? services.GetService<IOptions<BudgetOptions>>()?.Value;
}
