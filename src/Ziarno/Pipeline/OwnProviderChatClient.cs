using System.Globalization;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Pipeline;

/// <summary>
/// The client of a provider that is not a part of Ziarno. The layers above retry, change the model and count only <see cref="LlmException"/>, so
/// the exceptions of <see cref="HttpClient"/> and of a JSON reader become one here. The time limit works also when the client does not look at its
/// token: for a whole answer, and in a stream for each wait for the next update, because a long answer may well stream longer than that.
/// </summary>
internal sealed class OwnProviderChatClient(IChatClient innerClient, string provider, int? timeoutSeconds) : DelegatingChatClient(innerClient)
{
    private const int DefaultTimeoutSeconds = 600;

    /// <summary>
    /// How long a client may still take to end by itself after the time limit: its own exception, or an answer that has just arrived, says more
    /// about the cost than an estimate. A client that ignores its token is left behind after this.
    /// </summary>
    private static readonly TimeSpan CancellationGrace = TimeSpan.FromSeconds(1);

    private readonly TimeSpan _timeout = TimeSpan.FromSeconds(timeoutSeconds is > 0 and var seconds ? seconds : DefaultTimeoutSeconds);

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        using var limit = new CancellationTokenSource(_timeout);
        using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, AttemptDeadline.Current);
        try
        {
            var answer = base.GetResponseAsync(messages, options, call.Token);
            if (!await EndsInTimeAsync(answer, wait.Token).ConfigureAwait(false))
            {
                _ = ReleaseLateAsync(answer, null);
                throw new OperationCanceledException(cancellationToken.IsCancellationRequested ? cancellationToken : call.Token);
            }

            return await answer.ConfigureAwait(false);
        }
        catch (Exception ex) when (Translate(ex, options, call, cancellationToken) is { } error)
        {
            throw error;
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var limit = new CancellationTokenSource();
        using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, AttemptDeadline.Current);
        IAsyncEnumerator<ChatResponseUpdate> updates;
        try
        {
            updates = base.GetStreamingResponseAsync(messages, options, call.Token).GetAsyncEnumerator(call.Token);
        }
        catch (Exception ex) when (Translate(ex, options, call, cancellationToken) is { } error)
        {
            throw error;
        }

        var leftBehind = false;
        var finished = false;
        try
        {
            while (true)
            {
                try
                {
                    limit.CancelAfter(_timeout);
                    var next = updates.MoveNextAsync();
                    if (!next.IsCompleted)
                    {
                        var waiting = next.AsTask();
                        if (!await EndsInTimeAsync(waiting, wait.Token).ConfigureAwait(false))
                        {
                            leftBehind = true;   // an enumerator must not be disposed while it is still moving
                            _ = ReleaseLateAsync(waiting, updates);
                            throw new OperationCanceledException(cancellationToken.IsCancellationRequested ? cancellationToken : call.Token);
                        }

                        next = new(waiting);
                    }

                    if (!await next.ConfigureAwait(false))
                    {
                        if (limit.IsCancellationRequested && !finished)
                        {
                            throw new OperationCanceledException(call.Token);   // told to stop, the client ended its stream quietly
                        }

                        break;
                    }

                    limit.CancelAfter(Timeout.InfiniteTimeSpan);   // the time in which the caller works with the update does not count
                    finished |= updates.Current.FinishReason is not null;
                    if (limit.IsCancellationRequested && !finished)
                    {
                        // The client has already been told to stop, so only the end of a finished answer is worth passing on.
                        throw AttemptDeadline.Ended(cancellationToken.IsCancellationRequested ? cancellationToken : call.Token, updates.Current);
                    }
                }
                catch (Exception ex) when (Translate(ex, options, call, cancellationToken) is { } error)
                {
                    throw error;
                }

                yield return updates.Current;
            }
        }
        finally
        {
            if (!leftBehind)
            {
                limit.CancelAfter(_timeout);
                await CloseAsync(updates, wait.Token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Releases the stream within the same limits. After a limit it no longer matters how that ends: the caller gets the timeout.</summary>
    private static async Task CloseAsync(IAsyncEnumerator<ChatResponseUpdate> updates, CancellationToken limit)
    {
        var closing = updates.DisposeAsync().AsTask();
        if (await EndsInTimeAsync(closing, limit).ConfigureAwait(false) && !limit.IsCancellationRequested)
        {
            await closing.ConfigureAwait(false);
            return;
        }

        _ = closing.ContinueWith(static late => late.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// Waits for the client, but not longer than <see cref="CancellationGrace"/> after a time limit; false when it is still working then. A
    /// cancellation by the caller does not shorten the wait: the answer may still come with its exact cost, as it does in a hedge.
    /// </summary>
    private static async Task<bool> EndsInTimeAsync(Task work, CancellationToken limit)
    {
        await work.WaitAsync(limit).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (!work.IsCompleted)
        {
            await Task.WhenAny(work, Task.Delay(CancellationGrace, CancellationToken.None)).ConfigureAwait(false);
        }

        return work.IsCompleted;
    }

    /// <summary>Observes how a client that was left behind ends, and releases what it returns.</summary>
    private static async Task ReleaseLateAsync<T>(Task<T> work, IAsyncDisposable? source)
    {
        await ((Task)work).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);   // nobody waits for this answer any more
        try
        {
            if (work.IsCompletedSuccessfully)
            {
                (work.Result as IDisposable)?.Dispose();
            }

            if (source is not null)
            {
                await source.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // The call has already ended with a timeout or a cancellation.
        }
    }

    private LlmException? Translate(Exception exception, ChatOptions? options, CancellationTokenSource call, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        if (call.IsCancellationRequested
            && exception is OperationCanceledException or LlmException { Kind: LlmErrorKind.Unavailable or LlmErrorKind.Timeout, StatusCode: null })
        {
            return Error(LlmErrorKind.Timeout, string.Create(CultureInfo.InvariantCulture, $"no response within {_timeout.TotalSeconds:0} s"));
        }

        return exception switch
        {
            HttpRequestException { StatusCode: { } status } =>
                Error(ProviderHttp.KindForStatus((int)status), $"HTTP {(int)status}", (int)status),
            HttpRequestException or IOException or SocketException => Error(LlmErrorKind.Unavailable, $"connection failed ({Describe(exception)})"),
            JsonException => Error(LlmErrorKind.ServerError, "the response is not valid JSON"),
            OperationCanceledException or TimeoutException => Error(LlmErrorKind.Timeout, "the request timed out"),
            _ => null,
        };

        LlmException Error(LlmErrorKind kind, string what, int? status = null) => BilledUsage.Move(
            exception, new LlmException(kind, $"{provider}: {what} ({options?.ModelId}).", provider, options?.ModelId, status, innerException: exception)
            {
                IsProviderBillingFailure = status == 402,
            });
    }

    /// <summary>
    /// The kind of a failure without its text: a message written outside Ziarno can quote an address with a key or a part of the request, and the
    /// message of an <see cref="LlmException"/> goes to the logs and to the state of the model.
    /// </summary>
    private static string Describe(Exception exception)
    {
        var type = exception.GetType().Name;
        return exception switch
        {
            HttpRequestException { HttpRequestError: not HttpRequestError.Unknown and var error } => $"{type}, {error}",
            HttpIOException { HttpRequestError: not HttpRequestError.Unknown and var error } => $"{type}, {error}",
            SocketException socket => $"{type}, {socket.SocketErrorCode}",
            _ => type,
        };
    }
}
