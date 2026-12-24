using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Ziarno.OpenAI;

/// <summary>App Service identity used to get an Entra token for Azure OpenAI.</summary>
[Experimental(ZiarnoDiagnostics.AzureAppServiceIdentity)]
public sealed class AzureAppServiceIdentityOptions
{
    /// <summary>Entra resource for the token, e.g. https://ai.azure.com or https://cognitiveservices.azure.com.</summary>
    public string Resource { get; init; } = "https://cognitiveservices.azure.com";

    /// <summary>Client identifier of a user-assigned identity. Null selects the system-assigned identity of the application.</summary>
    public Guid? ClientId { get; init; }
}

[Experimental(ZiarnoDiagnostics.AzureAppServiceIdentity)]
internal sealed class AzureAppServiceAccessTokens
    : IAzureOpenAIAccessTokenSource, IDisposable
{
    private static readonly TimeSpan RefreshLead = TimeSpan.FromMinutes(2);
    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly Func<(string? Endpoint, string? Header)> _readEnvironment;
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private readonly string _query;
    private Token? _cached;
    private int _disposed;

    internal AzureAppServiceAccessTokens(string query, TimeProvider time, Func<(string? Endpoint, string? Header)>? readEnvironment = null)
    {
        _query = query;
        _time = time;
        _readEnvironment = readEnvironment ?? ReadEnvironment;
        _http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        })
        {
            Timeout = TimeSpan.FromSeconds(5),
            MaxResponseContentBufferSize = 64 * 1024,
        };
    }

    internal static string BuildQuery(AzureAppServiceIdentityOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!PlainHttpUri(options.Resource, out var resource) || resource.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("The Entra token resource requires an HTTPS address.", nameof(options));
        }

        if (options.ClientId == Guid.Empty)
        {
            throw new ArgumentException("The identity client identifier must not be empty.", nameof(options));
        }

        var query = "api-version=2019-08-01&resource=" + Uri.EscapeDataString(options.Resource);
        return options.ClientId is { } clientId ? query + "&client_id=" + clientId.ToString("D") : query;
    }

    public async ValueTask<string> GetAccessTokenAsync(string providerName, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (FreshToken() is { } cached)
        {
            return cached.Value;
        }

        await _refresh.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (FreshToken() is { } current)
            {
                return current.Value;
            }

            var token = await FetchAsync(providerName, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _cached, token);
            return token.Value;
        }
        finally
        {
            _refresh.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Volatile.Write(ref _cached, null);
            _http.Dispose();
            // The semaphore works only in managed code. Operations in progress release it after the HTTP client is canceled.
        }
    }

    private Token? FreshToken() =>
        Volatile.Read(ref _cached) is { } token && token.RefreshAfter > _time.GetUtcNow() ? token : null;

    private async Task<Token> FetchAsync(string providerName, CancellationToken cancellationToken)
    {
        var (endpoint, header) = _readEnvironment();
        if (!PlainHttpUri(endpoint, out var uri) || !ValidHeaderValue(header))
        {
            throw new LlmException(LlmErrorKind.Unauthorized, "App Service did not provide the managed identity settings.", providerName);
        }

        // The address and the header come from the App Service environment. The transport does not forward the header through a proxy or a redirect.
        using var request = new HttpRequestMessage(HttpMethod.Get, new UriBuilder(uri) { Query = _query }.Uri);
        request.Headers.TryAddWithoutValidation("X-IDENTITY-HEADER", header);
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var kind = response.StatusCode switch
                {
                    HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => LlmErrorKind.Unauthorized,
                    HttpStatusCode.TooManyRequests => LlmErrorKind.RateLimited,
                    _ => LlmErrorKind.Unavailable,
                };
                var retry = response.Headers.RetryAfter?.Delta;
                if (retry is null && response.Headers.RetryAfter?.Date is { } date)
                {
                    var delay = date - _time.GetUtcNow();
                    retry = delay > TimeSpan.Zero ? delay : null;
                }

                throw new LlmException(kind, "Getting an App Service token failed.", providerName,
                    statusCode: (int)response.StatusCode, retryAfter: retry);
            }

            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var payload = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = payload.RootElement;
            var token = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("access_token", out var rawToken)
                && rawToken.ValueKind == JsonValueKind.String ? rawToken.GetString() : null;
            if (!ValidHeaderValue(token) || !root.TryGetProperty("expires_on", out var rawExpiry) || !TryExpiry(rawExpiry, out var expires))
            {
                throw InvalidResponse(providerName);
            }

            var now = _time.GetUtcNow();
            if (expires <= now)
            {
                throw InvalidResponse(providerName);
            }

            var lead = TimeSpan.FromTicks(Math.Min(RefreshLead.Ticks, (expires - now).Ticks / 2));
            return new Token(token, expires - lead);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LlmException(LlmErrorKind.Timeout, "Timed out getting an App Service token.", providerName);
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            throw new LlmException(LlmErrorKind.Unavailable, "Cannot read the App Service token.", providerName);
        }
        catch (JsonException)
        {
            throw InvalidResponse(providerName);
        }
    }

    private static LlmException InvalidResponse(string providerName) =>
        new(LlmErrorKind.Unavailable, "App Service returned an invalid token or expiration time.", providerName);

    private static bool TryExpiry(JsonElement value, out DateTimeOffset expires)
    {
        long seconds = 0;
        var parsed = value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetInt64(out seconds),
            JsonValueKind.String => long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out seconds),
            _ => false,
        };
        if (parsed && seconds > 0 && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            expires = DateTimeOffset.FromUnixTimeSeconds(seconds);
            return true;
        }

        expires = default;
        return false;
    }

    private static bool ValidHeaderValue([NotNullWhen(true)] string? value) =>
        !string.IsNullOrEmpty(value) && value.All(character => character is >= '!' and <= '~');

    private static bool PlainHttpUri(string? address, [NotNullWhen(true)] out Uri? result)
    {
        result = null;
        return ValidHeaderValue(address) && Uri.TryCreate(address, UriKind.Absolute, out result)
            && (result.Scheme == Uri.UriSchemeHttp || result.Scheme == Uri.UriSchemeHttps)
            && result.UserInfo.Length == 0 && result.Fragment.Length == 0 && result.Query.Length == 0;
    }

    private static (string? Endpoint, string? Header) ReadEnvironment() =>
        (Environment.GetEnvironmentVariable("IDENTITY_ENDPOINT"), Environment.GetEnvironmentVariable("IDENTITY_HEADER"));

    private sealed class Token(string value, DateTimeOffset refreshAfter)
    {
        public string Value { get; } = value;
        public DateTimeOffset RefreshAfter { get; } = refreshAfter;
    }
}
