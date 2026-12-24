using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Ziarno;
using Ziarno.OpenAI;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Token source backed by the server-side managed identity of App Service.</summary>
[Experimental(ZiarnoDiagnostics.AzureAppServiceIdentity)]
public static class AzureAppServiceIdentityServiceCollectionExtensions
{
    /// <summary>
    /// Registers the default token source for <c>Settings:TokenSource=Application</c>. An existing registration of an application source takes precedence.
    /// </summary>
    public static IServiceCollection AddAzureAppServiceOpenAITokens(this IServiceCollection services, AzureAppServiceIdentityOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(registration => registration.ServiceType == typeof(IAzureOpenAIAccessTokenSource) && !registration.IsKeyedService))
        {
            return services;
        }

        var query = AzureAppServiceAccessTokens.BuildQuery(options ?? new AzureAppServiceIdentityOptions());
        services.TryAddSingleton<IAzureOpenAIAccessTokenSource>(provider =>
            new AzureAppServiceAccessTokens(query, provider.GetService<TimeProvider>() ?? TimeProvider.System));
        return services;
    }
}
