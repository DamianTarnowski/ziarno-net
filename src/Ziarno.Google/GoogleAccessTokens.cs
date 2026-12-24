using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ziarno.Providers;

namespace Ziarno.Google;

/// <summary>
/// Google access token (cloud-platform scope) from an Application Default Credentials file: <c>authorized_user</c>
/// (refresh token from <c>gcloud auth application-default login</c>) or <c>service_account</c> (RS256 JWT). The token is kept
/// in memory and refreshed 5 minutes before it expires. The file content never reaches logs or exceptions.
/// Public because other Google APIs can use it too (e.g. the Ranking API).
/// </summary>
public sealed class GoogleAccessTokens(IHttpClientFactory httpClientFactory, TimeProvider? time = null)
{
    private const string DefaultTokenUri = "https://oauth2.googleapis.com/token";
    private const string Scope = "https://www.googleapis.com/auth/cloud-platform";

    /// <summary>The fetch comes before the request to the model, so the time limits of the task do not cover it.</summary>
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(15);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly IGoogleAccessTokenSource? _applicationSource;

    internal GoogleAccessTokens(IHttpClientFactory httpClientFactory, TimeProvider? time, IGoogleAccessTokenSource? applicationSource)
        : this(httpClientFactory, time) => _applicationSource = applicationSource;

    internal async ValueTask<string> GetTokenAsync(VertexSettings settings, CancellationToken cancellationToken)
    {
        if (!settings.UseApplicationTokens)
        {
            return await GetTokenAsync(settings.CredentialsPath, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (_applicationSource is null)
        {
            throw new LlmException(LlmErrorKind.Unauthorized, "Google: TokenSource=Application requires a registered IGoogleAccessTokenSource.",
                provider: settings.ProviderName);
        }

        string token;
        try
        {
            token = await _applicationSource.GetAccessTokenAsync(settings.ProviderName, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LlmException(LlmErrorKind.Unavailable,
                "Google: the application token source aborted the request although the call was not canceled.", provider: settings.ProviderName);
        }
        catch (HttpRequestException ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = ex.StatusCode is { } code ? (int?)code : null;
            var kind = status is >= 400 and < 500 and not 408 and not 429 ? LlmErrorKind.Unauthorized : LlmErrorKind.Unavailable;
            // The source's message or InnerException may contain an address with credentials. Keep the category and the code, not their content.
            throw new LlmException(kind, "Google: could not get a token from the application source.",
                provider: settings.ProviderName, statusCode: status);
        }
        catch (Exception error) when (error is not (LlmException or OperationCanceledException or OutOfMemoryException or AccessViolationException))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The source may use libraries whose exceptions Ziarno does not know. The application can supply a more precise category.
            throw new LlmException(LlmErrorKind.Unavailable,
                "Google: could not get a token from the application source.", provider: settings.ProviderName);
        }

        if (!IsBearerToken(token))
        {
            throw new LlmException(LlmErrorKind.Unauthorized, "Google: the application source did not return a valid access token.",
                provider: settings.ProviderName);
        }

        return token;
    }

    private static bool IsBearerToken(string? token)
    {
        // RFC 6750 §2.1: b64token, not the general parameter list of the AuthenticationHeaderValue header.
        if (string.IsNullOrEmpty(token) || token[0] == '=') return false;
        var padding = false;
        foreach (var character in token)
        {
            if (character == '=') { padding = true; continue; }
            if (padding || !(char.IsAsciiLetterOrDigit(character) || character is '-' or '.' or '_' or '~' or '+' or '/')) return false;
        }

        return true;
    }

    /// <summary>Default ADC path: <c>GOOGLE_APPLICATION_CREDENTIALS</c>, or the user's gcloud file when it is not set.</summary>
    public static string DefaultCredentialsPath() =>
        Environment.GetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS") is { Length: > 0 } path
            ? path
            : OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "gcloud", "application_default_credentials.json")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "gcloud", "application_default_credentials.json");

    /// <summary>Billing project stored in the ADC file (<c>quota_project_id</c>), if present.</summary>
    public static string? QuotaProject(string credentialsPath)
    {
        try
        {
            return JsonNode.Parse(File.ReadAllText(credentialsPath))?["quota_project_id"] is JsonValue value
                && value.TryGetValue<string>(out var project) ? project : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public async Task<string> GetTokenAsync(string credentialsPath, CancellationToken cancellationToken)
    {
        var entry = _entries.GetOrAdd(credentialsPath, _ => new Entry());
        try
        {
            return await entry.Fetch.GetAsync(
                () => entry.FreshToken(_time), ct => FetchAsync(entry, credentialsPath, ct), FetchTimeout, provider: null, cancellationToken).ConfigureAwait(false);
        }
        catch (LlmException ex) when (ex.Kind != LlmErrorKind.Unauthorized && entry.KeepCurrent(_time) is { } usable)
        {
            // The refresh starts before the token expires, so a short failure of the token server does not matter yet.
            return usable;
        }
    }

    private async Task<string> FetchAsync(Entry entry, string credentialsPath, CancellationToken cancellationToken)
    {
        var credentials = await ReadCredentialsAsync(credentialsPath, cancellationToken).ConfigureAwait(false);
        var form = Str(credentials["type"]) switch
        {
            "authorized_user" => new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = Required(credentials, "client_id"),
                ["client_secret"] = Required(credentials, "client_secret"),
                ["refresh_token"] = Required(credentials, "refresh_token"),
            },
            "service_account" => new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                ["assertion"] = ServiceAccountAssertion(credentials, _time),
            },
            var type => throw new LlmException(
                LlmErrorKind.Unauthorized,
                $"Google: unsupported credential type \"{type ?? "(none)"}\" — use authorized_user or service_account."),
        };

        var http = httpClientFactory.CreateClient("ziarno-google-oauth");
        using var content = new FormUrlEncodedContent(form);
        HttpResponseMessage response;
        try
        {
            response = await http.PostAsync(Str(credentials["token_uri"]) ?? DefaultTokenUri, content, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            throw new LlmException(LlmErrorKind.Timeout, "Google OAuth: connection timed out.", innerException: ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or System.Net.Sockets.SocketException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new LlmException(LlmErrorKind.Unavailable, $"Google OAuth: no connection ({ex.Message}).", innerException: ex);
        }

        using (response)
        {
            string body;
            try
            {
                body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
            {
                throw new LlmException(LlmErrorKind.Timeout, "Google OAuth: timed out reading the response.", innerException: ex);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or System.Net.Sockets.SocketException)
            {
                throw new LlmException(LlmErrorKind.Unavailable, $"Google OAuth: connection dropped while reading the response ({ex.Message}).", innerException: ex);
            }

            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                var kind = status switch
                {
                    408 => LlmErrorKind.Timeout,
                    429 => LlmErrorKind.RateLimited,
                    >= 500 => LlmErrorKind.Unavailable,
                    _ => LlmErrorKind.Unauthorized,
                };
                var retryAfter = Ziarno.Providers.ProviderHttp.RetryAfter(response.Headers, _time);
                var message = kind == LlmErrorKind.Unauthorized
                    ? $"Google OAuth {status}: credentials rejected — renew the ADC file (gcloud auth application-default login)."
                    : $"Google OAuth {status}: transient token server error.";
                throw new LlmException(kind, message, statusCode: status, retryAfter: retryAfter);
            }

            JsonNode? json;
            try
            {
                json = JsonNode.Parse(body);
            }
            catch (JsonException ex)
            {
                throw ProviderHttp.InvalidJson("the Google OAuth response", body.Length, ex, provider: null, model: null);
            }

            if (json is not JsonObject)
            {
                throw new LlmException(LlmErrorKind.ServerError, "Google OAuth: the JSON response is not an object.");
            }

            var token = Str(json["access_token"]);
            if (!IsBearerToken(token))
            {
                throw new LlmException(LlmErrorKind.Unauthorized, "Google OAuth: response without a valid access_token.");
            }

            var lifetime = TryReadLifetimeSeconds(json["expires_in"]) ?? 3600.0;
            var clampedSeconds = Math.Clamp(lifetime, 0.0, 86_400.0 * 365.0);
            var now = _time.GetUtcNow();
            var refreshSeconds = clampedSeconds > 600.0 ? clampedSeconds - 300.0 : clampedSeconds / 2.0;
            Volatile.Write(ref entry.State, new TokenState(token!, now.AddSeconds(refreshSeconds), now.AddSeconds(clampedSeconds)));
            return token!;
        }
    }

    private static async Task<JsonObject> ReadCredentialsAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            return JsonNode.Parse(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false)) as JsonObject
                ?? throw new LlmException(LlmErrorKind.Unauthorized, $"Google: the credentials file {path} is not a JSON object.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new LlmException(LlmErrorKind.Unauthorized, $"Google: cannot read the credentials file {path} ({ex.GetType().Name}).", innerException: ex);
        }
    }

    private static string Required(JsonObject credentials, string field) =>
        Str(credentials[field]) is { Length: > 0 } value
            ? value
            : throw new LlmException(LlmErrorKind.Unauthorized, $"Google: the credentials file is missing the {field} field.");

    /// <summary>Service account JWT (RFC 7523) signed with RS256 using the private key from the file.</summary>
    private static string ServiceAccountAssertion(JsonObject credentials, TimeProvider time)
    {
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var header = new JsonObject { ["alg"] = "RS256", ["typ"] = "JWT" };
        if (Str(credentials["private_key_id"]) is { } keyId)
        {
            header["kid"] = keyId;
        }

        var claims = new JsonObject
        {
            ["iss"] = Required(credentials, "client_email"),
            ["scope"] = Scope,
            ["aud"] = Str(credentials["token_uri"]) ?? DefaultTokenUri,
            ["iat"] = now,
            ["exp"] = now + 3600,
        };
        var unsigned = Base64Url(Encoding.UTF8.GetBytes(header.ToJsonString())) + "." + Base64Url(Encoding.UTF8.GetBytes(claims.ToJsonString()));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(Required(credentials, "private_key"));
        var signature = rsa.SignData(Encoding.ASCII.GetBytes(unsigned), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return unsigned + "." + Base64Url(signature);
    }

    private static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static double? TryReadLifetimeSeconds(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<long>(out var whole))
        {
            return whole;
        }

        if (value.TryGetValue<double>(out var real) && double.IsFinite(real))
        {
            return real;
        }

        return null;
    }

    private static string? Str(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private sealed record TokenState(string Token, DateTimeOffset RefreshBefore, DateTimeOffset Expires);

    private sealed class Entry
    {
        private static readonly TimeSpan Pause = TimeSpan.FromSeconds(30);

        public SharedFetch Fetch { get; } = new();

        public TokenState? State;

        public string? FreshToken(TimeProvider time) =>
            Volatile.Read(ref State) is { } current && time.GetUtcNow() < current.RefreshBefore ? current.Token : null;

        /// <summary>After a failed refresh: the token that still works for a while, and the next attempt after a pause; null when it is about to expire.</summary>
        public string? KeepCurrent(TimeProvider time)
        {
            var now = time.GetUtcNow();
            if (Volatile.Read(ref State) is not { } current || current.Expires - now <= Pause)
            {
                return null;
            }

            if (now >= current.RefreshBefore)
            {
                // Not over a newer token that another call has just stored.
                var next = now + Pause;
                Interlocked.CompareExchange(ref State, current with { RefreshBefore = next < current.Expires - Pause ? next : current.Expires - Pause }, current);
            }

            return current.Token;
        }
    }
}
