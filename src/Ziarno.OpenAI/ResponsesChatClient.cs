using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Ziarno.Providers;

namespace Ziarno.OpenAI;

/// <summary>
/// <see cref="IChatClient"/> on the Responses API (<c>POST {endpoint}/openai/v1/responses</c> in Azure, <c>/v1/responses</c> in OpenAI).
/// The model is selected by <see cref="ChatOptions.ModelId"/> (in Azure: the deployment name).
/// </summary>
internal sealed partial class ResponsesChatClient(
    OpenAISettings settings,
    IHttpClientFactory httpClientFactory,
    ILogger<ResponsesChatClient> logger) : IChatClient
{
    private readonly ChatClientMetadata _metadata = new(settings.TelemetryName, settings.BaseUri);

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var body = ResponsesRequest.Prepare(messages, options, settings, stream: false, this, out var binding);
        var model = options!.ModelId!;
        WarnOmittedSampling(options, body, model);
        using var response = await SendAsync(body.ToJsonString(), model, stream: false, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync(response, model, binding, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ChatResponse> ReadJsonAsync(HttpResponseMessage response, string model, string? binding, CancellationToken cancellationToken)
    {
        ChatResponse result;
        try
        {
            var payload = await ProviderHttp.ReadStringAsync(response, settings.RequestTimeout, settings.ProviderName, model, cancellationToken)
                .ConfigureAwait(false);
            result = ProviderHttp.ParseJson(payload, settings.ProviderName, model,
                root => ResponsesParser.Parse(root, settings.ProviderName, model, binding));
        }
        catch (LlmException e) when (binding is not null && e.ChatRecovery != ChatRecoveryMode.Stop)
        {
            throw e.WithoutRecovery();
        }
        LogCompleted(logger, settings.ProviderName, model, result.FinishReason?.Value, RequestId(response));
        return result;
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var body = ResponsesRequest.Prepare(messages, options, settings, stream: true, this, out var binding);
        var model = options!.ModelId!;
        WarnOmittedSampling(options, body, model);
        using var response = await SendAsync(body.ToJsonString(), model, stream: true, cancellationToken).ConfigureAwait(false);
        if (string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            // A gateway answered a streaming request with plain JSON (e.g. an error in a 200 response), which the SSE reader would skip.
            foreach (var update in (await ReadJsonAsync(response, model, binding, cancellationToken).ConfigureAwait(false)).ToChatResponseUpdates())
            {
                yield return update;
            }

            yield break;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var state = new ResponsesStreamState(settings.ProviderName, model, binding);
        await using var events = StreamReaders.ReadServerSentEventsAsync(
            stream, settings.StreamIdleTimeout, settings.ProviderName, model, cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            IReadOnlyList<ChatResponseUpdate> updates;
            try
            {
                if (!await events.MoveNextAsync().ConfigureAwait(false))
                {
                    state.EnsureCompleted();
                    break;
                }

                updates = ProviderHttp.ParseStreamEvent(events.Current, settings.ProviderName, model, state.Apply);
            }
            catch (LlmException e) when (binding is not null && e.ChatRecovery != ChatRecoveryMode.Stop)
            {
                throw e.WithoutRecovery();
            }
            foreach (var update in updates)
            {
                yield return update;
            }

            if (state.IsCompleted)
            {
                break;
            }
        }

    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is not null ? null
        : serviceType == typeof(ChatClientMetadata) ? _metadata
        : serviceType == typeof(ModelTransportSupport) ? ModelTransportSupport.Complete
        : serviceType.IsInstanceOfType(this) ? this
        : null;

    public void Dispose()
    {
    }

    private async Task<HttpResponseMessage> SendAsync(string body, string model, bool stream, CancellationToken cancellationToken)
    {
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;
        using var request = await settings.CreateRequestAsync("responses", body, stream, cancellationToken).ConfigureAwait(false);

        // Without streaming, the headers arrive only after the whole response has been generated.
        var headersTimeout = stream ? settings.HeadersTimeout : settings.RequestTimeout;
        var response = await ProviderHttp.SendAsync(http, request, headersTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        using (response)
        {
            var error = await ReadErrorAsync(response, model, cancellationToken).ConfigureAwait(false);
            var exception = settings.ResponsesScope is null
                ? OpenAIErrors.FromHttp((int)response.StatusCode, response.Headers, error, settings.ProviderName, model)
                : ChatCompletionsErrors.FromHttp((int)response.StatusCode, response.Headers, error, settings.ProviderName, model, liteLlm: true);
            LogFailed(logger, settings.ProviderName, model, (int)response.StatusCode, exception.ProviderCode, RequestId(response));
            throw exception;
        }
    }

    private async Task<string> ReadErrorAsync(HttpResponseMessage response, string model, CancellationToken cancellationToken)
    {
        try
        {
            return await ProviderHttp.ReadStringAsync(response, ProviderHttp.ErrorBodyTimeout, settings.ProviderName, model, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (LlmException)
        {
            return "";
        }
    }

    private static string? RequestId(HttpResponseMessage response) =>
        response.Headers.TryGetValues("x-request-id", out var ids) ? ids.FirstOrDefault()
        : response.Headers.TryGetValues("apim-request-id", out var apim) ? apim.FirstOrDefault()
        : null;

    /// <summary>
    /// The Responses API has no stop sequences, seed, penalties and <c>top_k</c>, and GPT-6 with reasoning refuses <c>temperature</c> and
    /// <c>top_p</c>; the warning is logged once per model.
    /// </summary>
    private void WarnOmittedSampling(ChatOptions options, System.Text.Json.Nodes.JsonObject body, string model)
    {
        if (((options.Temperature is not null && !body.ContainsKey("temperature")) || (options.TopP is not null && !body.ContainsKey("top_p")))
            && _samplingWarned.TryAdd(model, 0))
        {
            LogSamplingOmitted(logger, settings.ProviderName, model);
        }

        string[] missing =
        [
            .. options.StopSequences is { Count: > 0 } ? ["StopSequences"] : Array.Empty<string>(),
            .. options.Seed is not null ? ["Seed"] : Array.Empty<string>(),
            .. options.TopK is not null ? ["TopK"] : Array.Empty<string>(),
            .. options.FrequencyPenalty is not null ? ["FrequencyPenalty"] : Array.Empty<string>(),
            .. options.PresencePenalty is not null ? ["PresencePenalty"] : Array.Empty<string>(),
        ];
        if (missing.Length > 0 && _optionsWarned.TryAdd(model, 0))
        {
            LogOptionsOmitted(logger, settings.ProviderName, model, string.Join(", ", missing));
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _samplingWarned = new(StringComparer.Ordinal);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _optionsWarned = new(StringComparer.Ordinal);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Provider} ({Model}): {Omitted} set by the application are not sent, because the Responses API has no such fields.")]
    private static partial void LogOptionsOmitted(ILogger logger, string provider, string model, string omitted);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Provider} ({Model}): temperature and top_p set by the application are omitted, because this model " +
        "accepts them only with reasoning \"none\".")]
    private static partial void LogSamplingOmitted(ILogger logger, string provider, string model);

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Provider} {Model}: response {FinishReason} (request {RequestId})")]
    private static partial void LogCompleted(ILogger logger, string provider, string model, string? finishReason, string? requestId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Provider} {Model}: HTTP {Status} {Code} (request {RequestId})")]
    private static partial void LogFailed(ILogger logger, string provider, string model, int status, string? code, string? requestId);
}
