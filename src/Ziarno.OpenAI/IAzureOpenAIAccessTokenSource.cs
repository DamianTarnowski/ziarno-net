namespace Ziarno.OpenAI;

/// <summary>
/// Microsoft Entra token source owned by the application. Register it as a singleton; the application is responsible for concurrent access,
/// selecting the identity for a named provider, permissions and token refresh. AzureOpenAI uses it with
/// <c>Settings:TokenSource=Application</c>. The token is read for every server request and Realtime connection.
/// </summary>
public interface IAzureOpenAIAccessTokenSource
{
    /// <summary>Access token without the Bearer prefix, with the scope appropriate for the Azure OpenAI resource.</summary>
    ValueTask<string> GetAccessTokenAsync(string providerName, CancellationToken cancellationToken);
}
