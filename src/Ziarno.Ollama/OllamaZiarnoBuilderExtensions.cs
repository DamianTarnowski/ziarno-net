using Ziarno.Ollama;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the Ollama provider. In the DI namespace like <c>AddZiarno</c>, so the application needs no extra <c>using</c>.</summary>
public static class OllamaZiarnoBuilderExtensions
{
    /// <summary>Provider of type <c>Ollama</c>.</summary>
    public static ZiarnoBuilder AddOllama(this ZiarnoBuilder builder) => builder.AddProvider<OllamaProvider>();
}
