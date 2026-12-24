using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Ziarno.Audit;

namespace Ziarno.Providers;

internal sealed class LiteLlmOnlyRegistry(IServiceProvider services)
{
    private readonly Lazy<(LiteLlmOnlyPolicy? Gateway, LiteLlmDataClassPolicy? Classes, string? KeyFile)> _policy = new(() =>
    {
        var options = services.GetRequiredService<IOptions<ZiarnoOptions>>().Value;
        var errors = new List<string>();
        var policy = LiteLlmOnlyPolicy.Read(options, errors);
        var classes = LiteLlmDataClassPolicy.Read(options, errors);
        if (errors.Count != 0)
            throw new OptionsValidationException(Options.DefaultName, typeof(ZiarnoOptions), errors);
        return (policy, classes, options.Transport.LiteLlmApplicationKeyFile);
    });

    internal LiteLlmOnlyPolicy? Current => _policy.Value.Gateway;
    internal LiteLlmDataClassPolicy? DataClasses => _policy.Value.Classes;
    internal string? ApplicationKeyFile => _policy.Value.KeyFile;
    internal AiAuditEmitter? Audit => services.GetService<AiAuditEmitter>();
    internal Activities.IAiSwitchGate? Switch => services.GetService<Activities.IAiSwitchGate>();
    internal ILogger? SwitchLogger => services.GetService<ILogger<LiteLlmOnlyHandler>>();
}

internal sealed class LiteLlmOnlyFilter(LiteLlmOnlyRegistry registry) : IHttpMessageHandlerBuilderFilter
{
    public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
    {
        next(builder);
        if (LiteLlmOnlyPolicy.Governs(builder.Name))
        {
            var boundary = new LiteLlmOnlyHandler(registry, builder.Name!) { InnerHandler = builder.PrimaryHandler };
            builder.PrimaryHandler = new LiteLlmKeyFileHandler(registry, builder.Name!) { InnerHandler = boundary };
        }
    };
}

internal sealed class LiteLlmOnlyPolicy(Uri gateway, HashSet<string> providerClients)
{
    internal Uri Gateway => gateway;
    internal bool GovernsProvider(string provider) => providerClients.Contains(ProviderContext.HttpClientNameFor(provider));
    // Clients of optional packages: data sources, then services that call models directly.
    private static readonly HashSet<string> DataClients = new(StringComparer.OrdinalIgnoreCase)
    {
        "ziarno-qdrant", "ziarno-graph", "ziarno-mcp",
    };

    private static readonly HashSet<string> DirectClients = new(StringComparer.OrdinalIgnoreCase)
    {
        "ziarno-systemone", "ziarno-google-oauth", "ziarno-vertex-ranking",
    };

    private static readonly HashSet<string> SupportedProviders = new(StringComparer.OrdinalIgnoreCase)
    { "OpenAI", "OpenAICompatible", "Anthropic" };

    private static readonly HashSet<string> Inference = new(StringComparer.Ordinal)
    {
        "v1/chat/completions", "v1/responses", "v1/messages", "v1/embeddings",
    };

    internal static LiteLlmOnlyPolicy? Read(ZiarnoOptions options, List<string> errors)
    {
        if (options.Transport.LiteLlmApplicationKeyFile is { } path
            && (path.Any(char.IsControl) || !Path.IsPathFullyQualified(path) || options.Transport.LiteLlmOnlyEndpoint is null))
            errors.Add("The application key file requires an absolute path and the LiteLLM-only profile.");
        if (options.Transport.LiteLlmOnlyEndpoint is not { } address) return null;
        if (LiteLlmPinnedRequest.Origin(address) is not { } gateway || gateway.AbsolutePath.Contains('%')
            || gateway.AbsolutePath.Contains("//", StringComparison.Ordinal))
        {
            errors.Add("Transport:LiteLlmOnlyEndpoint requires an unambiguous LiteLLM HTTPS address or local HTTP.");
            return null;
        }

        var clients = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, provider) in options.Providers)
        {
            var client = ProviderContext.HttpClientNameFor(name);
            if (DataClients.Contains(client) || DirectClients.Contains(client) || RerankClient(client))
                errors.Add($"Providers:{name}: the provider name collides with one of Ziarno's auxiliary clients.");
            clients.Add(client);
            if (!SupportedProviders.Contains(provider.Type) || LiteLlmPinnedRequest.Origin(provider.Endpoint) != gateway)
                errors.Add($"Providers:{name}: the LiteLLM-only profile requires a supported type and the address of this gateway.");
            if (provider.Settings.TryGetValue("TokenSource", out var source)
                && string.Equals(source, "Application", StringComparison.OrdinalIgnoreCase))
                errors.Add($"Providers:{name}: the LiteLLM-only profile requires a gateway key instead of a provider identity.");
        }
        return new(gateway, clients);
    }

    internal static bool Governs(string? client) =>
        client?.StartsWith(ProviderConnections.ClientNamePrefix, StringComparison.OrdinalIgnoreCase) == true && !DataClients.Contains(client);

    private static bool RerankClient(string client) => string.Equals(client, "ziarno-rerank", StringComparison.OrdinalIgnoreCase)
        || client.StartsWith("ziarno-rerank-", StringComparison.OrdinalIgnoreCase);

    internal bool Allows(string client, HttpRequestMessage request)
    {
        var address = request.RequestUri;
        // The profile uses only TCP transport, which is checked before sending.
        if (request.Version >= HttpVersion.Version30
            || request.VersionPolicy is not (HttpVersionPolicy.RequestVersionOrLower or HttpVersionPolicy.RequestVersionExact)
            || address?.IsAbsoluteUri != true || address.UserInfo.Length != 0 || address.Fragment.Length != 0 || address.Query.Length != 0
            || !string.Equals(address.GetLeftPart(UriPartial.Authority), gateway.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)
            || !address.AbsolutePath.StartsWith(gateway.AbsolutePath, StringComparison.Ordinal)
            || address.AbsolutePath.Contains('%') || address.AbsolutePath.Contains("//", StringComparison.Ordinal)
            || request.Headers.Host is { } host && !string.Equals(host, gateway.Authority, StringComparison.OrdinalIgnoreCase))
            return false;

        var path = gateway.MakeRelativeUri(address).OriginalString;
        if (RerankClient(client))
            return request.Method == HttpMethod.Post && path is "v1/rerank" or "rerank";
        return providerClients.Contains(client) &&
            (request.Method == HttpMethod.Post && Inference.Contains(path)
             || request.Method == HttpMethod.Get && request.Content is null && path is "v1/models" or "v1/model/info" or "key/info");
    }

    internal static LlmException Refused(string operation) => new(LlmErrorKind.InvalidRequest,
        $"{operation} is not available in the LiteLLM-only profile. It requires a confirmed route through the configured gateway.")
    { ChatRecovery = ChatRecoveryMode.Stop };
}

internal sealed class LiteLlmOnlyHandler(LiteLlmOnlyRegistry registry, string clientName)
    : DelegatingHandler
{
    internal static readonly HttpRequestOptionsKey<LiteLlmPinnedRequest.Receipt?> AttributionReceipt = new("Ziarno.LiteLlm.AttributionReceipt");
    private readonly object _terminalLock = new();
    private bool _secured;

    internal static bool ObservesModelAtBoundary(HttpMessageHandler? handler, HttpRequestMessage request) =>
        IsModelRequest(request) && FindBoundary(handler)?.ObservesModelAtBoundary() == true;

    internal static Task<HttpResponseMessage> SendControlAsync(HttpMessageHandler? handler, HttpRequestMessage outgoing,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, CancellationToken ct) =>
        FindBoundary(handler) is { } boundary ? boundary.SendControlAsync(outgoing, send, ct) : send(outgoing, ct);

    private static LiteLlmOnlyHandler? FindBoundary(HttpMessageHandler? handler)
    {
        while (handler is DelegatingHandler link)
        {
            if (link is LiteLlmOnlyHandler boundary) return boundary;
            handler = link.InnerHandler;
        }
        return null;
    }

    private bool ObservesModelAtBoundary() => registry.Switch is not null ||
        registry.Current is not null && (registry.DataClasses is not null || AiPublishedKnowledge.IsActive);

    private async Task<HttpResponseMessage> SendControlAsync(HttpRequestMessage outgoing,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var gate = registry.Switch;
        if (gate is null)
            return await send(outgoing, ct).ConfigureAwait(false);
        if (Activities.AiSwitchScope.Current is not { } context
            || Pipeline.ModelTransportObservation.CurrentCounter is not { } transfer)
            throw Activities.AiSwitchScope.Refused();

        var permit = await gate.TryEnterAsync(context, ct).ConfigureAwait(false) ?? throw Activities.AiSwitchScope.Refused();
        try
        {
            ct.ThrowIfCancellationRequested();
            var response = await send(outgoing, ct).ConfigureAwait(false);
            try
            {
                await response.Content.LoadIntoBufferAsync(LiteLlmCatalogEntry.MaxCatalogBytes, ct).ConfigureAwait(false);
                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }
        finally
        {
            await transfer.CompleteSwitchPermitAsync(permit, registry.SwitchLogger).ConfigureAwait(false);
        }
    }

    private static readonly AsyncLocal<bool> StoppingWork = new();

    /// <summary>
    /// A request that stops work at the provider (cancelling a batch) does not run a model, so the AI switch does not hold it back.
    /// The marker applies only inside <paramref name="stop"/>. The addresses of the LiteLLM-only profile are still checked.
    /// </summary>
    internal static async Task<T> StopWorkAsync<T>(Func<Task<T>> stop)
    {
        StoppingWork.Value = true;
        return await stop().ConfigureAwait(false);
    }

    private static bool IsModelRequest(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post && !StoppingWork.Value && !LiteLlmPinnedRequest.IsOwnDiagnostic(request)
        && !(request.Options.TryGetValue(LiteLlmReliabilityHandler.CatalogProbe, out var diagnostic) && diagnostic);

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        EnsureAllowed(request);
        if (request.Method == HttpMethod.Post && registry.Switch is not null)
            throw Activities.AiSwitchScope.Refused();
        if (request.Method == HttpMethod.Post && AiContentCapture.IsActive)
            throw LiteLlmOnlyPolicy.Refused("The content journal in a synchronous call");
        if (request.Method == HttpMethod.Post && LiteLlmPinnedRequest.AgentStepPin.RequiresIsolatedHistory)
            throw LiteLlmOnlyPolicy.Refused("Isolated history in a synchronous call");
        if (registry.DataClasses is not null && request.Method == HttpMethod.Post)
            throw LiteLlmDataClassPolicy.Refused("Data class mode requires an asynchronous model call.");
        return base.Send(request, cancellationToken);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        EnsureAllowed(request);
        var modelRequest = IsModelRequest(request);
        if (modelRequest && registry.Current is { } gateway && registry.DataClasses is { } classes)
        {
            var capture = AiContentCapture.ForRequest(LiteLlmDataClassPolicy.BoundText()?.Pseudonymized);
            var gate = new LiteLlmDataClassGate(classes, gateway.Gateway);
            var (pin, dataClass) = await gate.PrepareAsync(request,
                (outgoing, ct) => SendControlAsync(outgoing, base.SendAsync, ct), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var origin = AiAuditContext.Current;
            using var captured = capture is null ? null : await capture.PrepareAsync(request.Content!, cancellationToken).ConfigureAwait(false);
            var scoped = await SendModelAsync(request, cancellationToken, pin, dataClass).ConfigureAwait(false);
            try
            {
                await LiteLlmDataClassGate.ThrowAccessAsync(scoped, cancellationToken, control: false).ConfigureAwait(false);
                await LiteLlmDataClassGate.ThrowLimitAsync(scoped, cancellationToken, control: false).ConfigureAwait(false);
                if (scoped.IsSuccessStatusCode && scoped.Headers.TryGetValues("x-litellm-model-id", out var ids)
                    && !ids.SequenceEqual([pin.DeploymentId], StringComparer.Ordinal))
                    throw LiteLlmDataClassPolicy.Refused("The gateway confirmed a different deployment for the response.");
                if (scoped.IsSuccessStatusCode)
                    captured?.Confirm();
                if (scoped.IsSuccessStatusCode && classes.KeyBudgetWarningFraction is { } fraction
                    && origin is not null && registry.Audit is { Enabled: true } audit
                    && LiteLlmCall.Decimal(scoped.Headers, "x-litellm-key-max-budget") is > 0 and var limit
                    && LiteLlmCall.Decimal(scoped.Headers, "x-litellm-key-spend") is { } spend
                    && spend >= limit * fraction && spend < limit)
                    await audit.BudgetKeyWarningAsync(origin, pin.Alias, dataClass, spend, limit).ConfigureAwait(false);
                return scoped;
            }
            catch { scoped.Dispose(); throw; }
        }
        if (modelRequest && AiContentCapture.IsActive)
            throw LiteLlmOnlyPolicy.Refused("The content journal without a data class profile");
        return modelRequest
            ? await SendModelAsync(request, cancellationToken).ConfigureAwait(false)
            : await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendModelAsync(HttpRequestMessage request, CancellationToken ct,
        LiteLlmModelPin? pin = null, string? dataClass = null)
    {
        ct.ThrowIfCancellationRequested();
        if (Extraction.UntrustedStructuredRead.IsActive)
            await Extraction.UntrustedStructuredRead.CheckRequestAsync(request, ct).ConfigureAwait(false);
        if (LiteLlmPinnedRequest.AgentStepPin.RequiresIsolatedHistory)
        {
            var gateway = registry.Current ?? throw LiteLlmOnlyPolicy.Refused("Isolated history");
            await LiteLlmPinnedRequest.CheckIsolatedHistoryAsync(request, gateway, ct).ConfigureAwait(false);
        }

        var gate = registry.Switch;
        var observeKnowledge = registry.Current is not null && AiPublishedKnowledge.IsActive;
        if (pin is null && gate is null && !observeKnowledge)
            return await base.SendAsync(request, ct).ConfigureAwait(false);

        var publishedKnowledge = observeKnowledge ? await AiPublishedKnowledge.MatchAsync(request, ct).ConfigureAwait(false) : null;
        if (publishedKnowledge is not null)
        {
            if (registry.Audit is not { Enabled: true })
                throw LiteLlmOnlyPolicy.Refused("The journal of published knowledge use");
            request.Headers.CacheControl ??= new();
            request.Headers.CacheControl.NoCache = true;
            request.Headers.CacheControl.NoStore = true;
        }

        var transfer = Pipeline.ModelTransportObservation.CurrentCounter;
        IAsyncDisposable? permit = null;
        if (gate is not null)
        {
            if (Activities.AiSwitchScope.Current is not { } context || transfer is null)
                throw Activities.AiSwitchScope.Refused();
            permit = await gate.TryEnterAsync(context, ct).ConfigureAwait(false) ?? throw Activities.AiSwitchScope.Refused();
            if (ct.IsCancellationRequested)
            {
                await transfer.CompleteSwitchPermitAsync(permit, registry.SwitchLogger).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
        }

        Pipeline.ModelTransportObservation.LiteLlmObservation? observe;
        try
        {
            ct.ThrowIfCancellationRequested();
            request.Options.TryGetValue(AttributionReceipt, out var receipt);
            LiteLlmReliabilityHandler.PrepareDeferredTransmission(request);
            observe = Pipeline.ModelTransportObservation.StartLiteLlmCall(receipt, pin, dataClass, publishedKnowledge);
        }
        catch
        {
            if (permit is not null)
                await transfer!.CompleteSwitchPermitAsync(permit, registry.SwitchLogger).ConfigureAwait(false);
            throw;
        }

        HttpResponseMessage response;
        try
        {
            response = await base.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
        {
            // Hold the permit for reconciliation when the effect of the send is uncertain.
            if (error is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError or HttpRequestError.NameResolutionError })
            {
                if (permit is not null)
                    await transfer!.CompleteSwitchPermitAsync(permit, registry.SwitchLogger).ConfigureAwait(false);
            }
            else
            {
                observe?.MarkOutcomeUnknown();
            }
            throw;
        }

        observe?.Accept(response);
        if (permit is not null)
        {
            if (response.IsSuccessStatusCode)
                transfer!.TrackSwitchPermit(permit, response);
            else if (response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Unauthorized
                or System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound
                or System.Net.HttpStatusCode.RequestEntityTooLarge or System.Net.HttpStatusCode.UnsupportedMediaType
                or System.Net.HttpStatusCode.UnprocessableEntity or System.Net.HttpStatusCode.TooManyRequests)
                await transfer!.CompleteSwitchPermitAsync(permit, registry.SwitchLogger).ConfigureAwait(false);
        }
        return response;
    }

    private void EnsureAllowed(HttpRequestMessage request)
    {
        if (registry.Current is not { } policy) return;
        if (!policy.Allows(clientName, request)) throw LiteLlmOnlyPolicy.Refused("The model request");
        if (InnerHandler is SocketsHttpHandler socketHandler
            && (!ProviderConnections.UsesKnownConnection(socketHandler) || socketHandler.PlaintextStreamFilter is not null))
            throw LiteLlmOnlyPolicy.Refused("A custom connection to the model");
        if (Volatile.Read(ref _secured)) return;
        // First send, after options validation and outside the lock of the HTTP client factory.
        lock (_terminalLock)
        {
            if (_secured) return;
            switch (InnerHandler)
            {
                case SocketsHttpHandler sockets:
                    sockets.AllowAutoRedirect = false;
                    sockets.UseProxy = false;
                    break;
                case HttpClientHandler client:
                    client.AllowAutoRedirect = false;
                    client.UseProxy = false;
                    break;
                default:
                    throw LiteLlmOnlyPolicy.Refused("A custom model transport");
            }
            Volatile.Write(ref _secured, true);
        }
    }
}
