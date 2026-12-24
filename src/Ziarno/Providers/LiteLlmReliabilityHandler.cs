using System.Globalization;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Ziarno.Pipeline;

namespace Ziarno.Providers;

internal sealed class LiteLlmReliabilityHandler(
    LiteLlmReliabilityRegistry registry, string client, LiteLlmReliabilityPolicy? installed, X509Certificate2Collection? certificates)
    : DelegatingHandler
{
    internal static readonly HttpRequestOptionsKey<bool> CatalogProbe = new("Ziarno.LiteLlm.CatalogProbe");
    internal static readonly HttpRequestOptionsKey<bool> HasObservation = new("Ziarno.LiteLlm.HasObservation");
    private static readonly HttpRequestOptionsKey<LiteLlmReliabilityAttempt> DeferredAttempt = new("Ziarno.LiteLlm.DeferredAttempt");
    private int _disposed;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var current = registry.Find(client);
        if (current is null && installed is null)
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        if (current is null || current != installed || !current.Matches(request.RequestUri)
            || request.Headers.Host is { } host && !string.Equals(host, current.Gateway.Authority, StringComparison.OrdinalIgnoreCase))
            throw new LlmException(LlmErrorKind.InvalidRequest, "The LiteLLM transport requires a matching address and the current TLS configuration.")
            { ChatRecovery = ChatRecoveryMode.Stop };

        if (request.Method != HttpMethod.Post || request.Options.TryGetValue(CatalogProbe, out var probe) && probe)
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        var attempt = LiteLlmReliabilityAttempt.Current;
        if (attempt?.PossiblyDispatched == true)
            throw new LlmException(LlmErrorKind.Unavailable, "The LiteLLM attempt may already have reached the model.") { ChatRecovery = ChatRecoveryMode.Stop };
        var terminalObserves = LiteLlmOnlyHandler.ObservesModelAtBoundary(InnerHandler, request);
        if (terminalObserves)
        {
            Replace(request, "x-litellm-num-retries", "0");
            if (attempt is not null) request.Options.Set(DeferredAttempt, attempt);
        }
        else
        {
            PrepareTransmission(request, attempt);
        }

        var observe = terminalObserves || request.Options.TryGetValue(HasObservation, out var alreadyObserved) && alreadyObserved
            ? null : ModelTransportObservation.StartLiteLlmCall();
        if (observe is not null) request.Options.Set(HasObservation, true);
        try
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            observe?.Accept(response);
            return response;
        }
        catch (HttpRequestException e) when (e.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            throw new LlmException(LlmErrorKind.Unavailable, "The TLS identity of the LiteLLM gateway could not be verified.", innerException: e)
            { ChatRecovery = ChatRecoveryMode.Stop };
        }
    }

    internal static void PrepareDeferredTransmission(HttpRequestMessage request)
    {
        if (request.Options.TryGetValue(DeferredAttempt, out var attempt))
            PrepareTransmission(request, attempt);
    }

    private static void PrepareTransmission(HttpRequestMessage request, LiteLlmReliabilityAttempt? attempt)
    {
        Replace(request, "x-litellm-num-retries", "0");
        if (attempt is null) return;

        Replace(request, "x-litellm-timeout", attempt.GatewaySeconds.ToString("0.###", CultureInfo.InvariantCulture));
        if (request.Content is { } content) request.Content = new ObservedContent(content, attempt);
        else attempt.Dispatched();
    }

    private static void Replace(HttpRequestMessage request, string header, string value)
    {
        request.Headers.Remove(header);
        request.Content?.Headers.Remove(header);
        request.Headers.TryAddWithoutValidation(header, value);
    }

    private sealed class ObservedContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly LiteLlmReliabilityAttempt _attempt;

        internal ObservedContent(HttpContent inner, LiteLlmReliabilityAttempt attempt)
        {
            _inner = inner;
            _attempt = attempt;
            foreach (var header in inner.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _inner.Headers.ContentLength ?? 0;
            return _inner.Headers.ContentLength is not null;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            _attempt.Dispatched();
            return _inner.CopyToAsync(stream, context, ct);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing || Interlocked.Exchange(ref _disposed, 1) != 0 || certificates is null) return;
        foreach (var certificate in certificates) certificate.Dispose();
    }
}
