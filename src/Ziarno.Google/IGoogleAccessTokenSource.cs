namespace Ziarno.Google;

/// <summary>
/// Google OAuth token source owned by the application, e.g. a service identity on Cloud Run. Register it as a singleton;
/// the implementation is responsible for concurrent calls, caching, refreshing and the permissions of the identity.
/// The <c>Vertex</c> provider uses it only with <c>Settings:TokenSource=Application</c> and an explicit <c>ProjectId</c>.
/// Ziarno then does not fall back to an ADC file and does not keep the returned token in its own cache.
/// </summary>
public interface IGoogleAccessTokenSource
{
    /// <summary>
    /// Returns an access token (without the Bearer prefix) for a named provider from the Ziarno configuration.
    /// The name lets you separate the identities of several providers; it is not a user or tenant identifier.
    /// Do not write the token to logs, exceptions or persistent configuration. The cancellation token applies to this call.
    /// On failure you may throw a classified <see cref="LlmException"/>; Ziarno does not infer the identity policy from exception text.
    /// Internal cancellation and unclassified source failures are transient errors, reported without the source's message and inner
    /// exception. An HTTP error keeps its status code, and cancellation of the call propagates to the application.
    /// The token must match the b64token syntax of RFC 6750 §2.1.
    /// </summary>
    ValueTask<string> GetAccessTokenAsync(string providerName, CancellationToken cancellationToken);
}
