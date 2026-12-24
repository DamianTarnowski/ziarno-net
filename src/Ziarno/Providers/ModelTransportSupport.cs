namespace Ziarno.Providers;

/// <summary>
/// A client's declaration through <c>GetService</c>: all of its model transport attempts go through
/// <see cref="ProviderHttp.SendAsync"/> in the context of the Ziarno call. A decorator that mixes in other transports must not pass it on.
/// The counter covers HttpClient.SendAsync calls issued by the SDK, excluding OAuth and retries and redirects hidden inside handlers.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed class ModelTransportSupport
{
    private ModelTransportSupport() { }

    /// <summary>Complete observation of SDK attempts for a given client and API (for example chat or embeddings).</summary>
    public static ModelTransportSupport Complete { get; } = new();
}
