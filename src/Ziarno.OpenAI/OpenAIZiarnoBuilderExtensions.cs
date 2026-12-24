using Ziarno.OpenAI;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registration of the OpenAI/Azure OpenAI provider. It lives in the DI namespace, like <c>AddZiarno</c>, so the application needs no extra <c>using</c>.</summary>
public static class OpenAIZiarnoBuilderExtensions
{
    /// <summary>
    /// Adds the provider types <c>AzureOpenAI</c>, <c>OpenAI</c> and <c>AzureSpeech</c>, and <c>OpenAICompatible</c> for chat through
    /// <c>chat/completions</c> (OpenRouter, local OpenAI-compatible servers).
    /// </summary>
    public static ZiarnoBuilder AddOpenAI(this ZiarnoBuilder builder) =>
        builder.AddProvider<OpenAIProvider>().AddProvider<OpenAICompatibleProvider>();
}
