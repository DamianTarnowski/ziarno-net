namespace Ziarno.Providers;

/// <summary>
/// One request for everybody who waits for the same token, its failure included. In turns, the last of a hundred calls would learn after minutes that
/// the token server does not answer, and only then go to the fallback model.
/// </summary>
internal sealed class SharedFetch
{
    private readonly Lock _gate = new();
    private Task<string>? _running;

    /// <summary>The value that is still good, or the result of the running request, or of a new one.</summary>
    /// <param name="current">The value that is still good; null means that it has to be fetched. The request stores the new one.</param>
    /// <param name="fetch">The request. It is not cancelled with the caller, because others may wait for it.</param>
    /// <param name="limit">Limit of the request.</param>
    /// <param name="provider">Name of the provider for the error of this caller.</param>
    /// <param name="cancellationToken">Cancels only the waiting.</param>
    public async Task<string> GetAsync(
        Func<string?> current, Func<CancellationToken, Task<string>> fetch, TimeSpan limit, string? provider, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (current() is { } ready)
        {
            return ready;
        }

        Task<string> running;
        lock (_gate)
        {
            if (current() is { } fresh)
            {
                return fresh;
            }

            running = _running is { IsCompleted: false } shared ? shared : _running = Task.Run(() => FetchAsync(fetch, limit), CancellationToken.None);
        }

        try
        {
            return await running.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (LlmException ex)
        {
            // An exception of its own for each caller: the pipeline writes to it.
            throw new LlmException(ex.Kind, ex.Message, ex.Provider ?? provider, statusCode: ex.StatusCode, retryAfter: ex.RetryAfter, innerException: ex.InnerException);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Nobody may be left to see how it ends.
            _ = running.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            throw;
        }
    }

    private static async Task<string> FetchAsync(Func<CancellationToken, Task<string>> fetch, TimeSpan limit)
    {
        using var time = new CancellationTokenSource(limit);
        try
        {
            return await fetch(time.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (time.IsCancellationRequested)
        {
            throw new LlmException(LlmErrorKind.Timeout, "Getting an access token timed out.", innerException: ex);
        }
    }
}
