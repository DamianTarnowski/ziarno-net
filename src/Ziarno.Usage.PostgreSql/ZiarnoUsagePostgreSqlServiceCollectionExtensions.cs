using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Ziarno;
using Ziarno.Usage.PostgreSql;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers usage records and budgets kept in PostgreSQL.</summary>
public static class ZiarnoUsagePostgreSqlServiceCollectionExtensions
{
    /// <summary>
    /// Writes every model call to a PostgreSQL table in the background. Create the table at startup with <see cref="PostgresUsageSink.EnsureCreatedAsync"/>;
    /// take reports from the registered <see cref="PostgresUsageSink"/>.
    /// </summary>
    public static IServiceCollection AddZiarnoUsagePostgreSql(this IServiceCollection services, Action<PostgresUsageOptions> configure)
    {
        var options = new PostgresUsageOptions();
        configure(options);
        services.TryAddSingleton(sp => new PostgresUsageSink(options, sp.GetService<ILoggerFactory>()?.CreateLogger("Ziarno.Usage")));

        // Registered once even when called twice; otherwise each record would be written several times.
        if (!services.Any(d => d.ServiceType == typeof(ILlmUsageSink) && d.ImplementationFactory?.Method.DeclaringType == typeof(ZiarnoUsagePostgreSqlServiceCollectionExtensions)))
        {
            services.AddSingleton<ILlmUsageSink>(Sink);
        }

        return services;
    }

    private static ILlmUsageSink Sink(IServiceProvider services) => services.GetRequiredService<PostgresUsageSink>();

    /// <summary>
    /// A budget shared by all instances of the application: daily and monthly limits of tenants and users, a reservation before each model call and
    /// a settlement after it. Create the tables at startup with <see cref="PostgresLlmBudget.EnsureCreatedAsync"/>. The payer comes from
    /// <c>LlmBudget.For</c>, and in background work from <c>ZiarnoContext</c>.
    /// </summary>
    public static IServiceCollection AddZiarnoBudgetPostgreSql(this IServiceCollection services, Action<PostgresBudgetOptions> configure)
    {
        var options = new PostgresBudgetOptions();
        configure(options);
        services.TryAddSingleton(sp => new PostgresLlmBudget(options, sp.GetService<TimeProvider>(), sp.GetService<ILoggerFactory>()?.CreateLogger("Ziarno.Budget")));
        services.TryAddSingleton<Ziarno.Budgets.ILlmBudget>(sp => sp.GetRequiredService<PostgresLlmBudget>());
        return services;
    }
}
