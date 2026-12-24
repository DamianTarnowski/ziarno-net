using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.OpenAI;

/// <summary>
/// OpenAI / Azure OpenAI speech synthesis: <c>POST /audio/speech</c>. gpt-4o-mini-tts always uses <c>stream_format: sse</c>, because only
/// then does the response include usage (<c>speech.audio.done</c>: text and audio tokens), so the cost comes from the provider and not
/// from an estimate. For WAV and PCM it requests raw 24 kHz PCM (the WAV header from OpenAI has 0xFFFFFFFF sizes); mp3 and opus are
/// passed through. tts-1 / tts-1-hd work without SSE and without instructions and are billed by characters. Text longer than the
/// request limit (4096 characters) is sent in parts split at sentences.
/// </summary>
internal sealed class OpenAITextToSpeechClient(OpenAISettings settings, IHttpClientFactory httpClientFactory) : ITextToSpeechClient
{
    /// <summary>Character limit of one <c>/audio/speech</c> request (4096) with a margin.</summary>
    public const int MaxCharacters = 4000;

    public async Task<TextToSpeechResponse> GetAudioAsync(string text, TextToSpeechOptions? options = null, CancellationToken cancellationToken = default)
    {
        var model = options?.ModelId ?? throw new ArgumentException("Ziarno.OpenAI: missing synthesis model (ModelId).", nameof(options));
        var format = SpeechFormat(options?.AudioFormat);
        var parts = SplitText(text, MaxCharacters);
        if (parts.Count > 1 && format == "opus")
        {
            throw new LlmException(LlmErrorKind.InvalidRequest, $"{settings.ProviderName} ({model}): text above {MaxCharacters} characters is supported only in WAV, PCM or MP3.",
                settings.ProviderName, model);
        }

        UsageDetails? usage = null;
        using var audio = new MemoryStream();
        try
        {
            for (var i = 0; i < parts.Count; i++)
            {
                var (bytes, partUsage) = await SpeechAsync(parts[i], model, format, options as ZiarnoTextToSpeechOptions ?? options, cancellationToken).ConfigureAwait(false);
                usage = usage is null ? partUsage : Add(usage, partUsage);
                if (format == "mp3" && parts.Count > 1)
                {
                    SpeechHttp.WriteTrimmedMp3Chunk(audio, bytes, stripLeadingId3v2: i > 0, stripTrailingId3v1: i < parts.Count - 1, stripVbrHeaderFrame: true);
                }
                else
                {
                    audio.Write(bytes);
                }

                if (audio.Length > SpeechHttp.MaxAudioBytes)
                {
                    throw new LlmException(LlmErrorKind.ServerError,
                        $"{settings.ProviderName} ({model}): the joined recording exceeds the limit of {SpeechHttp.MaxAudioBytes} bytes.",
                        settings.ProviderName, model);
                }
            }

            if (audio.Length == 0)
            {
                if (BilledByCharacters(model))
                {
                    usage = null;   // counted from the text, not reported by the provider
                }

                throw new LlmException(LlmErrorKind.ServerError, $"{settings.ProviderName} ({model}): the provider returned an empty recording.", settings.ProviderName, model);
            }
        }
        catch (Exception ex)
        {
            SpeechHttp.AttachFinishedParts(ex, usage);
            throw;
        }

        var mediaType = format switch
        {
            "mp3" => "audio/mpeg",
            "opus" => "audio/ogg",
            _ => SpeechAudio.PcmMediaType(SpeechAudio.DefaultSampleRate),
        };
        return new TextToSpeechResponse([new DataContent(audio.ToArray(), mediaType)]) { ModelId = model, Usage = usage };
    }

    private async Task<(byte[] Audio, UsageDetails Usage)> SpeechAsync(
        string text, string model, string format, TextToSpeechOptions? options, CancellationToken cancellationToken)
    {
        var byCharacters = BilledByCharacters(model);
        using var request = await settings.CreateRequestAsync("audio/speech", Body(text, model, format, options), stream: !byCharacters, cancellationToken).ConfigureAwait(false);
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;
        using var response = await ProviderHttp.SendAsync(http, request, settings.RequestTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var error = await ProviderHttp.ReadStringAsync(response, ProviderHttp.ErrorBodyTimeout, settings.ProviderName, model, cancellationToken)
                .ConfigureAwait(false);
            throw OpenAIErrors.FromHttp((int)response.StatusCode, response.Headers, error, settings.ProviderName, model);
        }

        if (byCharacters)
        {
            var bytes = await SpeechHttp.ReadBytesAsync(response, settings.RequestTimeout, settings.ProviderName, model, cancellationToken).ConfigureAwait(false);
            return (bytes, new UsageDetails { AdditionalCounts = new() { [ZiarnoKeys.Characters] = text.Length } });
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await ParseStreamAsync(
            StreamReaders.ReadServerSentEventsAsync(stream, settings.StreamIdleTimeout, settings.ProviderName, model, cancellationToken),
            settings.ProviderName,
            model).ConfigureAwait(false);
    }

    /// <summary>Request body (no network access, so it can be tested).</summary>
    internal static string Body(string text, string model, string format, TextToSpeechOptions? options)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["input"] = text,
            ["voice"] = options?.VoiceId ?? "coral",
            ["response_format"] = format is "mp3" or "opus" ? format : "pcm",
        };
        if (!BilledByCharacters(model))
        {
            body["stream_format"] = "sse";
            if (options is ZiarnoTextToSpeechOptions { Instructions: { Length: > 0 } instructions })
            {
                body["instructions"] = instructions;
            }
        }

        if (options?.Speed is { } speed)
        {
            body["speed"] = Math.Clamp(speed, 0.25f, 4f);
        }

        return body.ToJsonString();
    }

    /// <summary>
    /// Synthesis SSE events: <c>speech.audio.delta</c> (base64 audio) and <c>speech.audio.done</c> (usage); <c>error</c> throws an exception.
    /// </summary>
    internal static async Task<(byte[] Audio, UsageDetails Usage)> ParseStreamAsync(IAsyncEnumerable<string> events, string provider, string model)
    {
        var audio = new MemoryStream();
        UsageDetails? usage = null;
        LlmException? corrupted = null;
        try
        {
            await foreach (var data in events.ConfigureAwait(false))
            {
                if (!data.StartsWith('{'))
                {
                    continue;   // [DONE]
                }

                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(data);
                }
                catch (JsonException ex)
                {
                    throw ProviderHttp.InvalidJson("a synthesis stream event", data.Length, ex, provider, model, LlmErrorKind.Unavailable);
                }

                using var _ = document;
                var root = document.RootElement;
                switch (ResponsesParser.String(root, "type"))
                {
                    case "speech.audio.delta" when ResponsesParser.String(root, "audio") is { } chunk:
                        try
                        {
                            audio.Write(Convert.FromBase64String(chunk));
                        }
                        catch (FormatException ex)
                        {
                            // The usage comes at the end of the stream, so the rest is still read.
                            corrupted ??= new LlmException(LlmErrorKind.Unavailable, $"{provider} ({model}): corrupted audio in the synthesis stream.", provider, model,
                                innerException: ex);
                        }

                        break;
                    case "speech.audio.done":
                        usage = root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object ? Usage(u) : null;
                        break;
                    case "error":
                        throw OpenAIErrors.FromErrorObject(root.TryGetProperty("error", out var error) ? error : root, provider, model);
                }
            }

            if (corrupted is not null)
            {
                throw corrupted;
            }

            if (usage is null)
            {
                throw new LlmException(LlmErrorKind.Unavailable, $"{provider} ({model}): the synthesis stream broke off before speech.audio.done.", provider, model);
            }

            return (audio.ToArray(), usage);
        }
        catch (Exception ex)
        {
            BilledUsage.Attach(ex, usage);   // reported before the stream failed
            throw;
        }
    }

    private static UsageDetails Usage(JsonElement usage)
    {
        var input = ResponsesParser.Long(usage, "input_tokens") ?? 0;
        var output = ResponsesParser.Long(usage, "output_tokens") ?? 0;
        return new UsageDetails
        {
            InputTokenCount = input,
            InputTextTokenCount = input,
            OutputTokenCount = output,
            OutputAudioTokenCount = output,
            TotalTokenCount = ResponsesParser.Long(usage, "total_tokens") ?? input + output,
        };
    }

    private static UsageDetails Add(UsageDetails total, UsageDetails next)
    {
        total.Add(next);
        return total;
    }

    /// <summary>tts-1 and tts-1-hd (including Azure deployments with "tts-1" in the name): no SSE, no instructions, billed by characters.</summary>
    internal static bool BilledByCharacters(string model) => model.Contains("tts-1", StringComparison.OrdinalIgnoreCase);

    internal static string SpeechFormat(string? format) => format?.Trim().ToLowerInvariant() switch
    {
        "mp3" or "audio/mpeg" => "mp3",
        "opus" or "audio/ogg" or "audio/opus" => "opus",
        _ => "pcm",
    };

    /// <summary>Splits text into parts of up to <paramref name="max"/> characters, cut at the end of a sentence (or at a space when a sentence is longer).</summary>
    internal static List<string> SplitText(string text, int max)
    {
        // The shared sentence splitter knows abbreviations, amounts and dates, and cuts a sentence longer than the limit at a comma or a space.
        var trimmed = text.Trim();
        return trimmed.Length == 0 ? [] : trimmed.Length <= max ? [trimmed] : [.. SpeechText.SplitSentences(trimmed, max)];
    }

    public async IAsyncEnumerable<TextToSpeechResponseUpdate> GetStreamingAudioAsync(
        string text, TextToSpeechOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetAudioAsync(text, options, cancellationToken).ConfigureAwait(false);
        foreach (var update in response.ToTextToSpeechResponseUpdates())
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

/// <summary>
/// OpenAI / Azure OpenAI transcription: <c>POST /audio/transcriptions</c> (multipart: model, file, language, hint,
/// <c>response_format: json</c>). Usage from the response: tokens (gpt-4o-transcribe, -mini: audio, hint text, output)
/// or time (<c>"type": "duration"</c>: gpt-transcribe, whisper-1) → <see cref="ZiarnoKeys.AudioDurationMs"/>.
/// </summary>
internal sealed class OpenAISpeechToTextClient(OpenAISettings settings, IHttpClientFactory httpClientFactory) : ISpeechToTextClient
{
    public async Task<SpeechToTextResponse> GetTextAsync(Stream audioSpeechStream, SpeechToTextOptions? options = null, CancellationToken cancellationToken = default)
    {
        var model = options?.ModelId ?? throw new ArgumentException("Ziarno.OpenAI: missing transcription model (ModelId).", nameof(options));
        var z = options as ZiarnoSpeechToTextOptions;
        using var buffer = new MemoryStream();
        await audioSpeechStream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        var mediaType = string.IsNullOrWhiteSpace(z?.MediaType) ? SpeechAudio.SniffMediaType(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)) : z.MediaType;

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(model), "model");
        var file = new ByteArrayContent(buffer.ToArray());
        file.Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType.Split(';')[0]);
        form.Add(file, "file", "audio." + SpeechAudio.Extension(mediaType));
        if (SpeechHttp.PrimaryLanguage(options?.SpeechLanguage) is { } language)
        {
            form.Add(new StringContent(language), "language");
        }

        if (z?.Prompt is { Length: > 0 } prompt)
        {
            form.Add(new StringContent(prompt), "prompt");
        }

        form.Add(new StringContent("json"), "response_format");
        using var request = await settings.CreateRequestAsync(HttpMethod.Post, "audio/transcriptions", form, cancellationToken).ConfigureAwait(false);
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;
        using var response = await ProviderHttp.SendAsync(http, request, settings.RequestTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        var payload = await ProviderHttp.ReadStringAsync(response, settings.RequestTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw OpenAIErrors.FromHttp((int)response.StatusCode, response.Headers, payload, settings.ProviderName, model);
        }

        return ProviderHttp.ParseJson(payload, settings.ProviderName, model, root => Parse(root, model));
    }

    /// <summary>Transcription <c>json</c> response → text and usage (no network access, so it can be tested on recordings).</summary>
    internal static SpeechToTextResponse Parse(string payload, string model)
    {
        using var document = JsonDocument.Parse(payload);
        return Parse(document.RootElement, model);
    }

    private static SpeechToTextResponse Parse(JsonElement root, string model)
    {
        var response = new SpeechToTextResponse(ResponsesParser.String(root, "text")?.Trim() ?? "") { ModelId = model };
        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            if (ResponsesParser.String(usage, "type") == "duration")
            {
                var seconds = usage.TryGetProperty("seconds", out var s) && s.TryGetDouble(out var value) ? value : 0;
                response.Usage = new UsageDetails { AdditionalCounts = new() { [ZiarnoKeys.AudioDurationMs] = (long)Math.Round(seconds * 1000) } };
            }
            else
            {
                var details = usage.TryGetProperty("input_token_details", out var d) ? d : default;
                response.Usage = new UsageDetails
                {
                    InputTokenCount = ResponsesParser.Long(usage, "input_tokens"),
                    InputAudioTokenCount = details.ValueKind == JsonValueKind.Object ? ResponsesParser.Long(details, "audio_tokens") : null,
                    InputTextTokenCount = details.ValueKind == JsonValueKind.Object ? ResponsesParser.Long(details, "text_tokens") : null,
                    OutputTokenCount = ResponsesParser.Long(usage, "output_tokens"),
                    TotalTokenCount = ResponsesParser.Long(usage, "total_tokens"),
                };
            }
        }

        return response;
    }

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

/// <summary>Small HTTP helpers shared by the speech clients.</summary>
internal static class SpeechHttp
{
    public const int MaxAudioBytes = 64 * 1024 * 1024;

    private static readonly int[] Mpeg1Layer3Bitrates = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0];
    private static readonly int[] Mpeg2Layer3Bitrates = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0];
    private static readonly int[] Mpeg1SampleRates = [44_100, 48_000, 32_000];
    private static readonly int[] Mpeg2SampleRates = [22_050, 24_000, 16_000];
    private static readonly int[] Mpeg25SampleRates = [11_025, 12_000, 8_000];

    /// <summary>Adds the usage of the finished parts of a long text to an error that stopped the synthesis; the failed part may carry its own.</summary>
    public static void AttachFinishedParts(Exception error, UsageDetails? finished)
    {
        if (finished is null)
        {
            return;
        }

        var usage = new UsageDetails();
        usage.Add(finished);
        if (BilledUsage.Take(error) is { } failed)
        {
            usage.Add(failed);
        }

        BilledUsage.Attach(error, usage);
    }

    /// <summary>Binary content (audio) with a timeout and a size limit (64 MiB); errors are reported as <see cref="LlmException"/>.</summary>
    public static Task<byte[]> ReadBytesAsync(HttpResponseMessage response, TimeSpan timeout, string provider, string model, CancellationToken ct) =>
        ReadBytesCoreAsync(response, timeout, provider, model, MaxAudioBytes, ct);

    internal static async Task<byte[]> ReadBytesCoreAsync(
        HttpResponseMessage response, TimeSpan timeout, string provider, string model, int maxBytes, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (response.Content.Headers.ContentLength is { } declared && declared > maxBytes)
            {
                throw new LlmException(LlmErrorKind.ServerError, $"{provider}: the recording exceeds the limit of {maxBytes} bytes ({model}).", provider, model);
            }

            // CopyToAsync (as in ProviderHttp.ReadStringCoreAsync) passes limit.Token to custom HttpContent types and does not buffer without a limit.
            using var bounded = new BoundedByteStream(maxBytes, $"{provider}: the recording exceeds the limit of {maxBytes} bytes ({model}).", provider, model);
            await response.Content.CopyToAsync(bounded, limit.Token).ConfigureAwait(false);
            return bounded.ToArray();
        }
        catch (LlmException)
        {
            throw;
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new LlmException(LlmErrorKind.Timeout, $"{provider}: the recording did not arrive within {timeout.TotalSeconds:0} s ({model}).", provider, model,
                innerException: ex);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or System.Net.Sockets.SocketException)
        {
            if (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException($"{provider}: receiving the recording was cancelled.", ex, ct);
            }

            if (limit.IsCancellationRequested)
            {
                throw new LlmException(LlmErrorKind.Timeout, $"{provider}: the recording did not arrive within {timeout.TotalSeconds:0} s ({model}).", provider, model,
                    innerException: ex);
            }

            throw new LlmException(LlmErrorKind.Unavailable, $"{provider}: the connection was dropped while receiving the recording ({ex.Message}).", provider, model,
                innerException: ex);
        }
    }

    private sealed class BoundedByteStream(int maxBytes, string overflowMessage, string provider, string model) : Stream
    {
        private readonly MemoryStream _buffer = new();
        private long _written;

        public byte[] ToArray() => _buffer.ToArray();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _written;
        public override long Position { get => _written; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > maxBytes - _written)
            {
                throw new LlmException(LlmErrorKind.ServerError, overflowMessage, provider, model);
            }

            _buffer.Write(buffer);
            _written += buffer.Length;
        }

        public override void WriteByte(byte value)
        {
            if (_written >= maxBytes)
            {
                throw new LlmException(LlmErrorKind.ServerError, overflowMessage, provider, model);
            }

            _buffer.WriteByte(value);
            _written++;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _buffer.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Writes an MP3 part to the shared stream: removes the stack of ID3v2 headers from parts after the first, removes the 128-byte
    /// ID3v1 footer from parts before the last, and with <paramref name="stripVbrHeaderFrame"/> also removes the
    /// <c>Xing</c>/<c>Info</c>/<c>VBRI</c> metadata frame (from every part, including the first), because its frame count covers one part
    /// only and would cut playback short in browsers.
    /// </summary>
    public static void WriteTrimmedMp3Chunk(
        Stream destination, ReadOnlySpan<byte> data, bool stripLeadingId3v2, bool stripTrailingId3v1, bool stripVbrHeaderFrame)
    {
        var end = data.Length;
        var id3End = SkipId3v2Headers(data, end);
        if (stripTrailingId3v1 && end - id3End >= 128
            && data[end - 128] == (byte)'T' && data[end - 127] == (byte)'A' && data[end - 126] == (byte)'G')
        {
            end -= 128;
        }

        var audioStart = id3End;
        if (stripVbrHeaderFrame && TryGetVbrHeaderFrameLength(data[id3End..end], out var vbrFrameLength))
        {
            audioStart += vbrFrameLength;
        }

        if (!stripLeadingId3v2 && id3End > 0)
        {
            destination.Write(data[..id3End]);
        }

        if (audioStart < end)
        {
            destination.Write(data[audioStart..end]);
        }
    }

    private static int SkipId3v2Headers(ReadOnlySpan<byte> data, int end)
    {
        var offset = 0;
        while (end - offset >= 10
            && data[offset] == (byte)'I' && data[offset + 1] == (byte)'D' && data[offset + 2] == (byte)'3'
            && data[offset + 3] < 0xFF && data[offset + 4] < 0xFF
            && (data[offset + 6] & 0x80) == 0 && (data[offset + 7] & 0x80) == 0
            && (data[offset + 8] & 0x80) == 0 && (data[offset + 9] & 0x80) == 0)
        {
            var size = (data[offset + 6] << 21) | (data[offset + 7] << 14) | (data[offset + 8] << 7) | data[offset + 9];
            var footer = data[offset + 3] >= 4 && (data[offset + 5] & 0x10) != 0 ? 10 : 0;
            var next = offset + 10 + size + footer;
            if (next <= offset || next > end)
            {
                break;
            }

            offset = next;
        }

        return offset;
    }

    /// <summary>Detects an MPEG Layer III frame that contains an <c>Xing</c>, <c>Info</c> or <c>VBRI</c> tag and returns its length in bytes.</summary>
    internal static bool TryGetVbrHeaderFrameLength(ReadOnlySpan<byte> data, out int frameLength)
    {
        frameLength = 0;
        if (data.Length < 4 || data[0] != 0xFF || (data[1] & 0xE0) != 0xE0)
        {
            return false;
        }

        var versionBits = (data[1] >> 3) & 0x03;
        var layerBits = (data[1] >> 1) & 0x03;
        if (versionBits == 1 || layerBits != 1)
        {
            return false;
        }

        var bitrateIndex = (data[2] >> 4) & 0x0F;
        var sampleRateIndex = (data[2] >> 2) & 0x03;
        var padding = (data[2] >> 1) & 0x01;
        var channelMode = (data[3] >> 6) & 0x03;
        if (bitrateIndex is 0 or 15 || sampleRateIndex == 3)
        {
            return false;
        }

        var isMpeg1 = versionBits == 3;
        var bitrateKbps = isMpeg1 ? Mpeg1Layer3Bitrates[bitrateIndex] : Mpeg2Layer3Bitrates[bitrateIndex];
        var sampleRate = versionBits switch
        {
            3 => Mpeg1SampleRates[sampleRateIndex],
            2 => Mpeg2SampleRates[sampleRateIndex],
            _ => Mpeg25SampleRates[sampleRateIndex],
        };
        if (bitrateKbps <= 0 || sampleRate <= 0)
        {
            return false;
        }

        var length = ((isMpeg1 ? 144_000 : 72_000) * bitrateKbps / sampleRate) + padding;
        if (length < 24 || length > data.Length)
        {
            return false;
        }

        var isMono = channelMode == 3;
        var xingOffset = isMpeg1 ? (isMono ? 21 : 36) : (isMono ? 13 : 21);
        var hasXingOrInfo = xingOffset + 4 <= length
            && (data.Slice(xingOffset, 4).SequenceEqual("Xing"u8) || data.Slice(xingOffset, 4).SequenceEqual("Info"u8));
        var hasVbri = 40 <= length && data.Slice(36, 4).SequenceEqual("VBRI"u8);
        if (!hasXingOrInfo && !hasVbri)
        {
            return false;
        }

        frameLength = length;
        return true;
    }

    /// <summary>"pl-PL" → "pl" (OpenAI and Whisper accept ISO-639-1).</summary>
    public static string? PrimaryLanguage(string? language) =>
        string.IsNullOrWhiteSpace(language) ? null : language.Split('-', '_')[0].Trim().ToLowerInvariant();
}
