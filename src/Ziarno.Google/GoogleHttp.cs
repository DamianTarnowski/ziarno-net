using System.Net;
using System.Text.RegularExpressions;
using Ziarno.Providers;

namespace Ziarno.Google;

/// <summary>Shared request handling for chat, embeddings, caching, token counting and speech.</summary>
internal static partial class GoogleHttp
{
    /// <summary>
    /// Retry a rejected Vertex application token once if the token source has supplied a new one.
    /// </summary>
    public static async Task<HttpResponseMessage> SendAsync(
        HttpClient http, VertexSettings settings, GoogleAccessTokens tokens, Uri uri, string body, string model, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var request = await settings.CreateRequestAsync(tokens, uri, body, cancellationToken).ConfigureAwait(false);
        var response = await ProviderHttp.SendAsync(http, request, timeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        if (!settings.UseApplicationTokens || !RejectsBearerToken(response))
            return response;

        try
        {
            // The application may already have renewed its token.
            using var refreshed = await settings.CreateRequestAsync(tokens, uri, body, cancellationToken).ConfigureAwait(false);
            if (string.Equals(request.Headers.Authorization?.Parameter, refreshed.Headers.Authorization?.Parameter, StringComparison.Ordinal))
                return response;

            response.Dispose();
            return await ProviderHttp.SendAsync(http, refreshed, timeout, settings.ProviderName, model, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static bool RejectsBearerToken(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.Unauthorized) return false;
        foreach (var challenge in response.Headers.WwwAuthenticate)
        {
            if (!string.Equals(challenge.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) || challenge.Parameter is null)
                continue;
            foreach (Match parameter in BearerParameters().Matches(challenge.Parameter))
            {
                if (string.Equals(parameter.Groups["name"].Value, "error", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(parameter.Groups["value"].Value.Trim().Trim('"'), "invalid_token", StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    [GeneratedRegex("""(?:^|,)\s*(?<name>[\w-]+)\s*=\s*(?<value>"(?:[^"\\]|\\.)*"|[^,"]*)(?=\s*(?:,|$))""", RegexOptions.CultureInvariant)]
    private static partial Regex BearerParameters();
}
