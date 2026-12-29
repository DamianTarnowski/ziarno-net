using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Ziarno;
using Ziarno.Budgets;
using Ziarno.Usage.Sqlite;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers usage records and budgets kept in a SQLite file.</summary>
[Experimental(ZiarnoDiagnostics.UsageSqlite)]
public static class ZiarnoUsageSqliteServiceCollectionExtensions
{
    /// <summary>Writes every model call to a SQLite file. Create the tables at startup with <see cref="SqliteUsageSink.EnsureCreatedAsync"/>.</summary>
    public static IServiceCollection AddZiarnoUsageSqlite(this IServiceCollection services, SqliteUsageOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        services.TryAddSingleton(options);
        services.TryAddSingleton<SqliteUsageSink>();
        if (!services.Any(registration => registration.ServiceType == typeof(ILlmUsageSink) && !registration.IsKeyedService
            && (registration.ImplementationType == typeof(SqliteUsageSink) || registration.ImplementationInstance is SqliteUsageSink
                || registration.ImplementationFactory?.Method.DeclaringType == typeof(ZiarnoUsageSqliteServiceCollectionExtensions))))
        {
            services.AddSingleton<ILlmUsageSink>(Sink);
        }
        return services;
    }

    /// <summary>A budget that survives a restart. Create the tables at startup with <see cref="SqliteLlmBudget.EnsureCreatedAsync"/>.</summary>
    public static IServiceCollection AddZiarnoBudgetSqlite(this IServiceCollection services, SqliteBudgetOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        services.TryAddSingleton(provider => new SqliteLlmBudget(options, provider.GetService<TimeProvider>()));
        services.TryAddSingleton<ILlmBudget>(provider => provider.GetRequiredService<SqliteLlmBudget>());
        return services;
    }

    private static ILlmUsageSink Sink(IServiceProvider services) => services.GetRequiredService<SqliteUsageSink>();
}
