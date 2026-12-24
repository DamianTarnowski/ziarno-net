using Ziarno.Google;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the Google provider. In the DI namespace like <c>AddZiarno</c>, so the application needs no extra <c>using</c>.</summary>
public static class GoogleZiarnoBuilderExtensions
{
    /// <summary>Provider of types <c>Vertex</c> (Gemini in Google Vertex AI) and <c>GeminiApi</c> (Gemini API with a key).</summary>
    public static ZiarnoBuilder AddGoogle(this ZiarnoBuilder builder) => builder.AddProvider<GoogleProvider>();
}
