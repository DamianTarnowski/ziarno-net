using System.Globalization;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Pipeline;

/// <summary>
/// The client of a provider that is not a part of Ziarno. The layers above retry, change the model and count only <see cref="LlmException"/>, so
/// the exceptions of <see cref="HttpClient"/> and of a JSON reader become one here, and the limit of a whole answer works also when the client
/// does not look at it.
/// </summary>
internal sealed class OwnProviderChatClient(IChatClient innerClient, string provider, int? timeoutSeconds) : DelegatingChatClient(innerClient)
{
    private const int DefaultTimeoutSeconds = 600;

    private readonly TimeSpan _timeout = TimeSpan.FromSeconds(timeoutSeconds is > 0 and var seconds ? seconds : DefaultTimeoutSeconds);

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        call.CancelAfter(_timeout);
        try
        {
            return await base.GetResponseAsync(messages, options, call.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && call.IsCancellationRequested
            && ex is OperationCanceledException or LlmException { Kind: LlmErrorKind.Unavailable or LlmErrorKind.Timeout, StatusCode: null })
        {
            throw BilledUsage.Move(ex, new LlmException(LlmErrorKind.Timeout,
                string.Create(CultureInfo.InvariantCulture, $"{provider}: no response within {_timeout.TotalSeconds:0} s ({options?.ModelId})."),
                provider, options?.ModelId, innerException: ex));
        }
        catch (Exception ex) when (Translate(ex, options, cancellationToken) is { } error)
        {
            throw error;
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        IAsyncEnumerator<ChatResponseUpdate> updates;
        try
        {
            updates = base.GetStreamingResponseAsync(messages, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
        }
        catch (Exception ex) when (Translate(ex, options, cancellationToken) is { } error)
        {
            throw error;
        }

        await using (updates.ConfigureAwait(false))
        {
            while (true)
            {
                try
                {
                    if (!await updates.MoveNextAsync().ConfigureAwait(false))
                    {
                        break;
                    }
                }
                catch (Exception ex) when (Translate(ex, options, cancellationToken) is { } error)
                {
                    throw error;
                }

                yield return updates.Current;
            }
        }
    }

    private LlmException? Translate(Exception exception, ChatOptions? options, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        return exception switch
        {
            HttpRequestException { StatusCode: { } status } =>
                Error(ProviderHttp.KindForStatus((int)status), $"HTTP {(int)status}", (int)status),
            HttpRequestException or IOException or SocketException => Error(LlmErrorKind.Unavailable, $"connection failed ({exception.Message})"),
            JsonException => Error(LlmErrorKind.ServerError, "the response is not valid JSON"),
            OperationCanceledException or TimeoutException => Error(LlmErrorKind.Timeout, "the request timed out"),
            _ => null,
        };

        LlmException Error(LlmErrorKind kind, string what, int? status = null) => BilledUsage.Move(
            exception, new LlmException(kind, $"{provider}: {what} ({options?.ModelId}).", provider, options?.ModelId, status, innerException: exception));
    }
}
