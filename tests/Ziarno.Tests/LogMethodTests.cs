using System.Reflection;
using Microsoft.Extensions.Logging;

namespace Ziarno.Tests;

/// <summary>
/// An exception of the application may quote prompts or tool arguments in its message, so a log method takes a <see cref="LoggedException"/>
/// and the compiler refuses anything else. <see cref="LlmException"/> describes the provider's error and keeps its message.
/// </summary>
public sealed class LogMethodTests
{
    [Fact]
    public void Log_methods_do_not_take_exceptions_with_their_messages()
    {
        Assembly[] assemblies =
        [
            typeof(IZiarno).Assembly, typeof(OpenAI.OpenAIProvider).Assembly, typeof(Anthropic.AnthropicProvider).Assembly,
            typeof(Google.GoogleProvider).Assembly, typeof(Ollama.OllamaProvider).Assembly,
        ];
        var methods = assemblies.SelectMany(a => a.GetTypes())
            .SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(m => m.GetCustomAttribute<LoggerMessageAttribute>() is not null)
            .ToList();

        Assert.True(methods.Count > 100, $"Only {methods.Count} log methods were found.");
        Assert.Empty(methods
            .Where(m => m.GetParameters().Any(p => typeof(Exception).IsAssignableFrom(p.ParameterType)
                && p.ParameterType != typeof(LoggedException) && p.ParameterType != typeof(LlmException)))
            .Select(m => $"{m.DeclaringType!.FullName}.{m.Name}"));
    }
}
