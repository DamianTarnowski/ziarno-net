using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.AI;
using Ziarno.Tools;

namespace Ziarno.Audit;

/// <summary>Content log store for one completed operation in a verified application scope.</summary>
[Experimental(ZiarnoDiagnostics.Evidence)]
public interface IAiContentLog
{
    /// <summary>
    /// Saves the exact bodies of confirmed requests after pseudonymization and the restored text shown to the user.
    /// The implementation either writes durably or reports an error before the text is returned to the application.
    /// </summary>
    ValueTask RecordAsync(AiAuditContext origin, string operationId, IReadOnlyList<ReadOnlyMemory<byte>> protectedRequests,
        string displayedResponse, CancellationToken cancellationToken);
}

/// <summary>Captures accepted request bodies after pseudonymization and saves the full result before releasing it.</summary>
[Experimental(ZiarnoDiagnostics.Evidence)]
public static class AiContentCapture
{
    private const int MaxBytes = 1024 * 1024;
    private const int MaxRequests = 32;
    private static readonly AsyncLocal<Frame?> Current = new();

    /// <summary>Saves the text of a correctly completed response within the scope of the given pseudonym map.</summary>
    public static Task<string> RecordTextAsync(IAiContentLog log, AiPseudonymizationSession session,
        Func<CancellationToken, Task<ChatResponse>> call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        return RecordAsync(log, session, async token =>
        {
            var response = await call(token).ConfigureAwait(false);
            if (response.FinishReason != ChatFinishReason.Stop)
                throw new InvalidDataException($"The content log requires a confirmed completion. The model finish reason is {response.FinishReason?.ToString() ?? "no code"}.");
            if (string.IsNullOrWhiteSpace(response.Text) || response.Messages.SelectMany(message => message.Contents)
                    .Any(content => content is not (TextContent or TextReasoningContent or UsageContent)))
                throw new InvalidDataException("The content log requires a non-empty text response.");

            return session.RestoreText(response.Text);
        }, cancellationToken);
    }

    /// <summary>Checks the whole stream and persists the result before releasing the first restored fragment.</summary>
    public static Task<string> RecordStreamAsync(IAiContentLog log, AiPseudonymizationSession session,
        Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        return RecordAsync(log, session, token => session.RestoreTextAsync(call(token), token), cancellationToken);
    }

    private static async Task<string> RecordAsync(IAiContentLog log, AiPseudonymizationSession session,
        Func<CancellationToken, Task<string>> readDisplayed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(session);
        if (AiAuditContext.Current is not { User: not null, Scope: not null, ObjectId: not null } origin
            || AiOperationScope.Current is not { } operation)
            throw new InvalidOperationException("The content log requires an operation, user, case (scope) and document.");
        if (Current.Value is not null)
            throw new InvalidOperationException("The content log already covers the current read.");

        session.RequireCurrent();
        var frame = new Frame(origin, operation.Id, session);
        string displayed;
        IReadOnlyList<ReadOnlyMemory<byte>> requests;
        Current.Value = frame;
        try
        {
            displayed = await readDisplayed(ct).ConfigureAwait(false);
            requests = frame.GetCompleted();
        }
        finally
        {
            frame.Close();
            Current.Value = null;
        }

        if (string.IsNullOrWhiteSpace(displayed) || System.Text.Encoding.UTF8.GetByteCount(displayed) > MaxBytes)
            throw new InvalidDataException("The content log requires a complete response within the size limit.");
        await log.RecordAsync(origin, operation.Id, requests, displayed, ct).ConfigureAwait(false);
        return displayed;
    }

    internal static bool IsActive => Current.Value is not null;

    internal static Frame? ForRequest(PseudonymizedWireRequest? proof)
    {
        if (Current.Value is not { } frame)
            return null;
        frame.RequireProof(proof);
        return frame;
    }

    internal sealed class Frame(AiAuditContext origin, string operationId, AiPseudonymizationSession session)
    {
        private readonly Lock _sync = new();
        private readonly List<ReadOnlyMemory<byte>> _completed = [];
        private int _bytes;
        private int _requests;
        private int _pending;
        private bool _closed;

        internal void RequireProof(PseudonymizedWireRequest? proof)
        {
            lock (_sync)
            {
                RequireCurrent();
                if (proof is null || !proof.BelongsTo(session))
                    throw new InvalidDataException("The content log requires a request from the active pseudonymization map.");
            }
        }

        internal async Task<Request> PrepareAsync(HttpContent content, CancellationToken ct)
        {
            if (content.Headers.ContentLength is not { } length || length is <= 0 or > MaxBytes)
                throw new InvalidDataException("The request exceeds the content log size limit.");

            lock (_sync)
            {
                RequireCurrent();
                if (length > MaxBytes - _bytes || _requests >= MaxRequests)
                    throw new InvalidDataException("The operation exceeds the request limit of the content log.");
                _requests++;
                _pending++;
                _bytes += (int)length;
            }
            try
            {
                var bytes = await content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                if (bytes.Length != length)
                    throw new InvalidDataException("The request body differs from the registered size.");
                return new(this, bytes);
            }
            catch
            {
                Release();
                throw;
            }
        }

        private void Confirm(byte[] bytes)
        {
            lock (_sync)
            {
                RequireCurrent();
                _completed.Add(bytes);
            }
        }

        internal IReadOnlyList<ReadOnlyMemory<byte>> GetCompleted()
        {
            lock (_sync)
            {
                RequireCurrent();
                if (_pending != 0)
                    throw new InvalidDataException("The operation still has requests in progress.");
                if (_completed.Count == 0)
                    throw new InvalidDataException("There is no confirmed request after pseudonymization.");
                _closed = true;
                return _completed.ToArray();
            }
        }

        internal void Close() { lock (_sync) _closed = true; }

        private void Release() { lock (_sync) _pending--; }

        internal sealed class Request(Frame frame, byte[] bytes) : IDisposable
        {
            internal void Confirm() => frame.Confirm(bytes);

            public void Dispose() => frame.Release();
        }

        private void RequireCurrent()
        {
            if (_closed || AiAuditContext.Current != origin || AiOperationScope.Current?.Id != operationId)
                throw new InvalidDataException("The content log can record only its own active operation.");
        }
    }
}
