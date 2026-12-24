using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Ziarno.Pipeline;

/// <summary>
/// Timeout of a single model round (<see cref="TaskOptions.RoundTimeoutSeconds"/>): from sending the request to the end of the response,
/// and for a stream to the last chunk (including a slowly trickling stream, which the silence timeout does not catch). It sits just above
/// the provider, below the retries: exceeding it is a <see cref="LlmErrorKind.Timeout"/> of one attempt, so with a fallback model the retry
/// layer hands over to failover immediately, and failover switches only this round. Earlier rounds and executed tools are already in the
/// history of the tool loop above failover and are not repeated. Tools run between rounds, so the clock is stopped for that time. In a
/// stream there is no switch after the first chunk (an answer must not be stitched together from two models); the error goes to the caller.
/// </summary>
internal sealed class RoundTimeoutChatClient(IChatClient innerClient, TimeSpan timeout, ModelRoute model, string task)
    : DelegatingChatClient(innerClient)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        using var deadline = new CancellationTokenSource(timeout);
        using var round = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        AttemptDeadline.Set(deadline.Token);
        try
        {
            return await base.GetResponseAsync(messages, options, round.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (Expired(ex, round, cancellationToken))
        {
            throw Timeout(ex);
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var deadline = new CancellationTokenSource();
        using var round = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        AttemptDeadline.Set(deadline.Token);
        var (started, finished) = (false, false);
        var left = timeout;   // only the time spent waiting for the model: a slow reader of the stream is not a slow model
        var updates = base.GetStreamingResponseAsync(messages, options, round.Token).GetAsyncEnumerator(round.Token);
        try
        {
            while (true)
            {
                bool hasNext;
                var usedUp = left <= TimeSpan.Zero || deadline.IsCancellationRequested;   // a timer can be a moment ahead of the measured time
                try
                {
                    var waiting = Stopwatch.GetTimestamp();
                    if (usedUp)
                    {
                        // The provider is still asked once: it ends with the usage it has received, or with the end of a finished answer.
                        await deadline.CancelAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        deadline.CancelAfter(left);
                    }

                    hasNext = await updates.MoveNextAsync().ConfigureAwait(false);
                    deadline.CancelAfter(System.Threading.Timeout.InfiniteTimeSpan);
                    left -= Stopwatch.GetElapsedTime(waiting);
                }
                catch (Exception ex) when (Expired(ex, round, cancellationToken))
                {
                    throw Timeout(ex);
                }

                if (!hasNext)
                {
                    if (deadline.IsCancellationRequested && !finished && !cancellationToken.IsCancellationRequested)
                    {
                        // A client may also end its stream quietly when it is told to stop, and that is not the end of the answer.
                        throw Timeout(new OperationCanceledException(round.Token));
                    }

                    yield break;
                }

                finished |= updates.Current.FinishReason is not null;
                usedUp |= !started && deadline.IsCancellationRequested;   // the caller has nothing yet, so another attempt is still possible
                if (usedUp && !finished && !cancellationToken.IsCancellationRequested)
                {
                    throw Timeout(AttemptDeadline.Ended(round.Token, updates.Current));   // a client that does not look at its token
                }

                started = true;
                yield return updates.Current;
            }
        }
        finally
        {
            try
            {
                await updates.DisposeAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (round.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // Closing the stream after the round timeout: a cancellation during cleanup must not hide the timeout.
            }
        }
    }

    /// <summary>
    /// An interruption by the round timeout, not by the caller: a cancellation, or a provider error caused by the cancellation (a broken stream
    /// read reported as <see cref="LlmErrorKind.Unavailable"/>, or the provider's own timeout). Another provider error that coincided with the
    /// end of the timeout (400, content filter) stays as it is and must not pass for a timeout.
    /// </summary>
    private static bool Expired(Exception error, CancellationTokenSource round, CancellationToken caller) =>
        round.IsCancellationRequested && !caller.IsCancellationRequested
        && error is OperationCanceledException or LlmException { Kind: LlmErrorKind.Unavailable or LlmErrorKind.Timeout, StatusCode: null };

    private LlmException Timeout(Exception inner) => BilledUsage.Move(inner, new LlmException(
        LlmErrorKind.Timeout,
        string.Create(CultureInfo.InvariantCulture,
            $"{model.Provider}: model round longer than {timeout.TotalSeconds:0.#} s (Tasks:{task}:RoundTimeoutSeconds, {model.ModelId})."),
        model.Provider,
        model.ModelId,
        innerException: inner));
}
