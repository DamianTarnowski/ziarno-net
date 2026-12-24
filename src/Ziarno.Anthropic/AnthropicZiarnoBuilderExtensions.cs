using Ziarno.Anthropic;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the Anthropic provider. Placed in the DI namespace like <c>AddZiarno</c>, so the application needs no extra <c>using</c>.</summary>
public static class AnthropicZiarnoBuilderExtensions
{
    /// <summary>Provider of type <c>Anthropic</c> (Claude through the Messages API).</summary>
    public static ZiarnoBuilder AddAnthropic(this ZiarnoBuilder builder) => builder.AddProvider<AnthropicProvider>();
}
