using System.Net;
using System.Net.Http.Headers;
using System.Security;
using System.Security.Cryptography;
using System.Text;

namespace Ziarno.Providers;

internal sealed class LiteLlmKeyFileHandler(LiteLlmOnlyRegistry registry, string clientName) : DelegatingHandler
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly string[] AlternateKeys = ["x-api-key", "api-key", "x-goog-api-key", "x-litellm-api-key"];
    private const int MaxFileBytes = 520;

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (registry.ApplicationKeyFile is not { } file)
            return base.Send(request, cancellationToken);
        RequireAddress(request);
        using var control = ControlCopy(request);
        var original = Capture(request);
        var key = ReadSync(file, cancellationToken);
        try
        {
            Apply(request, key);
            HttpResponseMessage response;
            try
            {
                response = base.Send(request, cancellationToken);
            }
            catch (LlmException e) when (IsRejectedApplicationKey(e, request, key))
            {
                _ = RefreshSync(file, cancellationToken);
                throw;
            }

            if (response.StatusCode != HttpStatusCode.Unauthorized)
                return response;

            LlmException? error;
            using (response)
                error = ReadAuthenticationFailure(response, cancellationToken);
            if (IsUnretryableAuthentication(error))
                throw error!;

            if (UsesApplicationKey(request, key))
            {
                var refreshed = RefreshSync(file, cancellationToken);
                if (control is not null && error is { Kind: LlmErrorKind.Unauthorized } && refreshed != key)
                {
                    RequireAddress(control);
                    Apply(control, refreshed);
                    var retried = base.Send(control, cancellationToken);
                    return CompleteControl(retried, request, cancellationToken);
                }
            }

            throw error ?? AuthenticationFailure();
        }
        finally
        {
            original.Restore(request);
            if (control is not null)
                control.Headers.Authorization = null;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (registry.ApplicationKeyFile is not { } file)
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        RequireAddress(request);
        using var control = ControlCopy(request);
        var original = Capture(request);
        var key = await ReadAsync(file, cancellationToken).ConfigureAwait(false);
        try
        {
            Apply(request, key);
            HttpResponseMessage response;
            try
            {
                response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (LlmException e) when (IsRejectedApplicationKey(e, request, key))
            {
                _ = await RefreshAsync(file, cancellationToken).ConfigureAwait(false);
                throw;
            }

            if (response.StatusCode != HttpStatusCode.Unauthorized)
                return response;

            LlmException? error;
            using (response)
                error = await ReadAuthenticationFailureAsync(response, cancellationToken).ConfigureAwait(false);
            if (IsUnretryableAuthentication(error))
                throw error!;

            if (UsesApplicationKey(request, key))
            {
                var refreshed = await RefreshAsync(file, cancellationToken).ConfigureAwait(false);
                if (control is not null && error is { Kind: LlmErrorKind.Unauthorized } && refreshed != key)
                {
                    RequireAddress(control);
                    Apply(control, refreshed);
                    var retried = await base.SendAsync(control, cancellationToken).ConfigureAwait(false);
                    return await CompleteControlAsync(retried, request, cancellationToken).ConfigureAwait(false);
                }
            }

            throw error ?? AuthenticationFailure();
        }
        finally
        {
            original.Restore(request);
            if (control is not null)
                control.Headers.Authorization = null;
        }
    }

    private void RequireAddress(HttpRequestMessage request)
    {
        if (registry.Current?.Allows(clientName, request) != true)
            throw LiteLlmOnlyPolicy.Refused("Using the application key");
    }

    private void Apply(HttpRequestMessage request, string key)
    {
        if (registry.DataClasses is { } policy && (key == policy.CatalogKey
            || key == policy.ScopedKey(LiteLlmDataZone.Local) || key == policy.ScopedKey(LiteLlmDataZone.EuropeanUnion)))
            throw InvalidFileKey();
        foreach (var header in AlternateKeys) request.Headers.Remove(header);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
    }

    private static bool UsesApplicationKey(HttpRequestMessage request, string key) =>
        request.Headers.Authorization is { Scheme: "Bearer" } authorization && authorization.Parameter == key;

    private static Credentials Capture(HttpRequestMessage request) =>
        new(request.Headers.Authorization, AlternateKeys.Select(name => (Name: name, Values:
            request.Headers.TryGetValues(name, out var values) ? values.ToArray() : null)).ToArray());

    private sealed record Credentials(AuthenticationHeaderValue? Authorization, (string Name, string[]? Values)[] Alternates)
    {
        internal void Restore(HttpRequestMessage request)
        {
            request.Headers.Authorization = Authorization;
            foreach (var (name, values) in Alternates)
            {
                request.Headers.Remove(name);
                if (values is not null) request.Headers.TryAddWithoutValidation(name, values);
            }
        }
    }

    private static HttpRequestMessage? ControlCopy(HttpRequestMessage original)
    {
        if (original.Method != HttpMethod.Get || original.Content is not null) return null;
        var request = new HttpRequestMessage(original.Method, original.RequestUri)
        {
            Version = original.Version,
            VersionPolicy = original.VersionPolicy,
        };
        foreach (var header in original.Headers) request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        foreach (var option in original.Options) request.Options.Set(new HttpRequestOptionsKey<object?>(option.Key), option.Value);
        return request;
    }

    private static bool IsRejectedApplicationKey(LlmException error, HttpRequestMessage request, string key) =>
        error is { Kind: LlmErrorKind.Unauthorized, StatusCode: 401, ProviderCode: "token_not_found_in_db" or "expired_key" }
        && UsesApplicationKey(request, key);

    private static bool IsUnretryableAuthentication(LlmException? error) =>
        error is { Kind: LlmErrorKind.Unavailable } or { ProviderCode: "upstream_authentication" };

    private static LlmException? ReadAuthenticationFailure(HttpResponseMessage response, CancellationToken ct) =>
        LiteLlmDataClassGate.IsGatewayUnauthorized(response)
            ? LiteLlmDataClassGate.ReadAccessError(response, ct)
            : UpstreamAuthenticationFailure();

    private static ValueTask<LlmException?> ReadAuthenticationFailureAsync(HttpResponseMessage response, CancellationToken ct) =>
        LiteLlmDataClassGate.IsGatewayUnauthorized(response)
            ? LiteLlmDataClassGate.ReadAccessErrorAsync(response, ct)
            : ValueTask.FromResult<LlmException?>(UpstreamAuthenticationFailure());

    private static HttpResponseMessage CompleteControl(
        HttpResponseMessage response, HttpRequestMessage original, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            using (response)
                throw ReadAuthenticationFailure(response, ct) ?? AuthenticationFailure();
        }
        response.RequestMessage = original;
        return response;
    }

    private static async Task<HttpResponseMessage> CompleteControlAsync(
        HttpResponseMessage response, HttpRequestMessage original, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            using (response)
                throw await ReadAuthenticationFailureAsync(response, ct).ConfigureAwait(false) ?? AuthenticationFailure();
        }
        response.RequestMessage = original;
        return response;
    }

    private static async ValueTask<string> RefreshAsync(string file, CancellationToken ct)
    {
        try { return await ReadAsync(file, ct).ConfigureAwait(false); }
        catch (LlmException) { throw AuthenticationFailure(); }
    }

    private static string RefreshSync(string file, CancellationToken ct)
    {
        try { return ReadSync(file, ct); }
        catch (LlmException) { throw AuthenticationFailure(); }
    }

    private static async ValueTask<string> ReadAsync(string file, CancellationToken ct)
    {
        var buffer = new byte[MaxFileBytes + 1];
        try
        {
            await using var stream = Open(file, FileOptions.Asynchronous);
            var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken: ct)
                .ConfigureAwait(false);
            return Decode(buffer, length);
        }
        catch (Exception e) when (InvalidFile(e))
        {
            throw InvalidFileKey();
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    private static string ReadSync(string file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Span<byte> buffer = stackalloc byte[MaxFileBytes + 1];
        try
        {
            using var stream = Open(file, FileOptions.None);
            return Decode(buffer, stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false));
        }
        catch (Exception e) when (InvalidFile(e))
        {
            throw InvalidFileKey();
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    private static bool InvalidFile(Exception e) =>
        e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException;

    private static FileStream Open(string file, FileOptions options) =>
        new(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1, options);

    private static string Decode(ReadOnlySpan<byte> buffer, int length)
    {
        if (length is 0 or > MaxFileBytes) throw InvalidFileKey();
        var key = StrictUtf8.GetString(buffer[..length]).TrimStart('\ufeff').Trim();
        if (key.Length is 0 or > 512 || key.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_' or '.' or '~' or '+' or '/' or '=')))
            throw InvalidFileKey();
        return key;
    }

    private static LlmException InvalidFileKey() =>
        new(LlmErrorKind.Unauthorized, "The file does not contain a current application key for the LiteLLM gateway.")
        { ChatRecovery = ChatRecoveryMode.Stop };

    private static LlmException UpstreamAuthenticationFailure() =>
        new(LlmErrorKind.Unauthorized, "The provider behind the LiteLLM gateway rejected the authentication.",
            statusCode: 401, providerCode: "upstream_authentication")
        { ChatRecovery = ChatRecoveryMode.Stop };

    private static LlmException AuthenticationFailure() =>
        new(LlmErrorKind.Unauthorized, "Authentication was refused on the LiteLLM route.", statusCode: 401)
        { ChatRecovery = ChatRecoveryMode.Stop };
}
