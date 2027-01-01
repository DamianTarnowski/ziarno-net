using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Providers;
using Ziarno.Usage.Sqlite;

namespace Ziarno.Tests;

// The tests project opts in to experimental areas. Inspect the metadata as a consumer
// would see it, including members whose return types need a separate diagnostic.
public sealed class CompatibilityContractTests
{
    [Fact]
    public void SQLite_and_provider_context_do_not_require_opt_in()
    {
        Type[] sqlite =
        [
            typeof(SqliteBudgetOptions), typeof(SqliteLlmBudget), typeof(SqliteUsageOptions),
            typeof(SqliteUsageBreakdown), typeof(SqliteUsageTotals), typeof(SqliteUsageSink),
            typeof(ZiarnoUsageSqliteServiceCollectionExtensions),
        ];
        var exported = typeof(SqliteUsageSink).Assembly.GetExportedTypes();
        Assert.All(sqlite, type => Assert.Contains(type, exported));
        foreach (var type in exported.Append(typeof(ProviderContext)))
        {
            CheckType(type);
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            foreach (var member in type.GetMembers(flags))
            {
                Assert.Null(member.GetCustomAttribute<ExperimentalAttribute>());
                if (member is MethodBase method)
                    CheckParameters(method);
                if (member is MethodInfo m)
                    CheckType(m.ReturnType);
                if (member is PropertyInfo property)
                    CheckType(property.PropertyType);
                if (member is FieldInfo field)
                    CheckType(field.FieldType);
            }
        }
    }

    [Fact]
    public void Chat_and_embedding_providers_need_no_suppression()
    {
        CheckType(typeof(IZiarnoProvider));
        CheckType(typeof(ProviderOptions));
        var registrations = typeof(ZiarnoBuilder).GetMethods().Where(m => m.Name == nameof(ZiarnoBuilder.AddProvider)).ToList();
        Assert.NotEmpty(registrations);
        Assert.All(registrations, method => Assert.Null(method.GetCustomAttribute<ExperimentalAttribute>()));
        Assert.Null(typeof(IZiarnoProvider).GetProperty(nameof(IZiarnoProvider.Types))!
            .GetCustomAttribute<ExperimentalAttribute>());
        string[] stable =
        [
            "get_Types", nameof(IZiarnoProvider.Validate), nameof(IZiarnoProvider.ValidateCredentials),
            nameof(IZiarnoProvider.CreateChatClient), nameof(IZiarnoProvider.GetChatModelCapabilities),
            nameof(IZiarnoProvider.CreateEmbeddingGenerator),
        ];
        var methods = typeof(IZiarnoProvider).GetMethods();
        var unmarked = methods.Where(m => m.GetCustomAttribute<ExperimentalAttribute>() is null).ToList();
        Assert.Equal(stable.Order(StringComparer.Ordinal), unmarked.Select(m => m.Name).Order(StringComparer.Ordinal));
        foreach (var method in unmarked)
        {
            CheckType(method.ReturnType);
            CheckParameters(method);
        }

        // Every other member has a default implementation. Adding a required one
        // would break existing providers.
        string[] required = ["CreateChatClient", "get_Types"];
        Assert.Equal(required, methods.Where(m => m.IsAbstract).Select(m => m.Name).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Optional_provider_extensions_keep_their_diagnostics()
    {
        foreach (var method in typeof(IZiarnoProvider).GetMethods())
        {
            if (method.GetCustomAttribute<ExperimentalAttribute>() is not { } marker)
                continue;
            var expected = method.Name switch
            {
                "CreateVideoProvider" or "VideoCapabilities" => "ZIARNO019",
                "CreateTextToSpeechClient" or "CreateSpeechToTextClient" or "CreateRealtimeClient"
                    or "CreateImageGenerator" or "CreateRealtimeBrowserProvider" => "MEAI001",
                _ => "ZIARNO006",
            };
            Assert.Equal(expected, marker.DiagnosticId);
        }

        Assert.Equal("MEAI001", typeof(RealtimeBrowserRequest).GetCustomAttribute<ExperimentalAttribute>()?.DiagnosticId);
        Assert.Equal("MEAI001", typeof(IRealtimeBrowserProvider).GetCustomAttribute<ExperimentalAttribute>()?.DiagnosticId);
    }

    private static void CheckParameters(MethodBase method)
    {
        foreach (var parameter in method.GetParameters())
            CheckType(parameter.ParameterType);
    }

    private static void CheckType(Type type)
    {
        Assert.Null(type.GetCustomAttribute<ExperimentalAttribute>());
        if (type.HasElementType)
            CheckType(type.GetElementType()!);
        foreach (var argument in type.GenericTypeArguments)
            CheckType(argument);
    }
}
