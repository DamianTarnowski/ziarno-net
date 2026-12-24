using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Ollama;

/// <summary>
/// Transcription with a local whisper.cpp server, e.g. <c>http://localhost:11435</c>, <c>POST /inference</c>
/// (multipart: <c>file</c> WAV/MP3/FLAC, <c>language</c>, <c>prompt</c>, <c>response_format=verbose_json</c>). Free and private
/// (the audio does not leave your network); the server chooses the model, so <c>Model</c> in the configuration is a label. With
/// <c>verbose_json</c> it returns the audio duration (<see cref="ZiarnoKeys.AudioDurationMs"/>) and utterance bounds
/// (<c>StartTime</c>/<c>EndTime</c>).
/// </summary>
internal sealed class WhisperCppSpeechToTextClient(OllamaSettings settings, IHttpClientFactory httpClientFactory) : ISpeechToTextClient
{
    public async Task<SpeechToTextResponse> GetTextAsync(Stream audioSpeechStream, SpeechToTextOptions? options = null, CancellationToken cancellationToken = default)
    {
        var model = options?.ModelId ?? "whisper";
        var z = options as ZiarnoSpeechToTextOptions;
        using var buffer = new MemoryStream();
        await audioSpeechStream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        var bytes = buffer.ToArray();
        var mediaType = string.IsNullOrWhiteSpace(z?.MediaType) ? SpeechAudio.SniffMediaType(bytes) : z.MediaType;

        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        if (!MediaTypeHeaderValue.TryParse(mediaType.Split(';')[0].Trim(), out var parsedMediaType))
        {
            throw new LlmException(LlmErrorKind.InvalidRequest, $"{settings.ProviderName} ({model}): invalid MIME type of the audio \"{mediaType}\".", settings.ProviderName, model);
        }

        file.Headers.ContentType = parsedMediaType;
        form.Add(file, "file", "audio." + SpeechAudio.Extension(mediaType));
        if (options?.SpeechLanguage is { Length: > 0 } language)
        {
            form.Add(new StringContent(language.Split('-', '_')[0].Trim().ToLowerInvariant()), "language");
        }

        if (z?.Prompt is { Length: > 0 } prompt)
        {
            form.Add(new StringContent(prompt), "prompt");
        }

        form.Add(new StringContent("verbose_json"), "response_format");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(settings.BaseUri, "inference")) { Content = form };
        if (!string.IsNullOrEmpty(settings.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        }

        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;
        using var response = await ProviderHttp.SendAsync(http, request, settings.RequestTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string errorBody;
            try
            {
                errorBody = await ProviderHttp.ReadStringAsync(response, ProviderHttp.ErrorBodyTimeout, settings.ProviderName, model, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (LlmException)
            {
                errorBody = "";
            }

            throw new LlmException(
                ProviderHttp.KindForStatus((int)response.StatusCode),
                $"{settings.ProviderName} ({model}) {(int)response.StatusCode}: {ProviderHttp.Shorten(errorBody)}",
                settings.ProviderName,
                model,
                (int)response.StatusCode,
                retryAfter: ProviderHttp.RetryAfter(response.Headers));
        }

        var payload = await ProviderHttp.ReadStringAsync(response, settings.RequestTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        return Parse(payload, model, settings.ProviderName);
    }

    /// <summary>whisper.cpp response (<c>json</c> or <c>verbose_json</c>) → text, audio duration, utterance bounds.</summary>
    internal static SpeechToTextResponse Parse(string payload, string model, string provider) =>
        ProviderHttp.ParseJson(payload, provider, model, root =>
        {
            if (OllamaChatClient.ExtractErrorMessage(root) is { } detail)
            {
                throw new LlmException(LlmErrorKind.InvalidRequest, $"{provider} ({model}): {detail}", provider, model);
            }

            // whisper.cpp breaks longer text with new lines (segment bounds); the caller gets a single line.
            var text = root.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String
                ? string.Join(' ', t.GetString()!.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                : "";
            var response = new SpeechToTextResponse(text) { ModelId = model };
            if (root.TryGetProperty("duration", out var duration)
                && duration.ValueKind == JsonValueKind.Number
                && duration.TryGetDouble(out var seconds)
                && double.IsFinite(seconds)
                && seconds >= 0
                && seconds <= 1e12)
            {
                response.Usage = new UsageDetails { AdditionalCounts = new() { [ZiarnoKeys.AudioDurationMs] = (long)Math.Round(seconds * 1000) } };
            }

            if (root.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array && segments.GetArrayLength() > 0)
            {
                response.StartTime = Seconds(segments[0], "start");
                response.EndTime = Seconds(segments[segments.GetArrayLength() - 1], "end");
            }

            return response;
        });

    private static TimeSpan? Seconds(JsonElement segment, string name) =>
        segment.ValueKind == JsonValueKind.Object
        && segment.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetDouble(out var seconds)
        && double.IsFinite(seconds)
        && seconds >= 0
        && seconds <= TimeSpan.MaxValue.TotalSeconds - 1
            ? TimeSpan.FromSeconds(seconds)
            : null;

    public async IAsyncEnumerable<SpeechToTextResponseUpdate> GetStreamingTextAsync(
        Stream audioSpeechStream, SpeechToTextOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetTextAsync(audioSpeechStream, options, cancellationToken).ConfigureAwait(false);
        foreach (var update in response.ToSpeechToTextResponseUpdates())
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}
