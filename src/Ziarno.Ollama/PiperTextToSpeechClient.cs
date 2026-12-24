using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Ollama;

/// <summary>Local Piper over HTTP: the server's single voice, POST /synthesize, PCM16 WAV without resampling.</summary>
internal sealed class PiperTextToSpeechClient(OllamaSettings settings, IHttpClientFactory httpClientFactory) : ITextToSpeechClient
{
    internal const int MaxWavBytes = 64 * 1024 * 1024;

    public async Task<TextToSpeechResponse> GetAudioAsync(string text, TextToSpeechOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var model = options?.ModelId ?? "piper";
        var format = options?.AudioFormat?.ToLowerInvariant() ?? "wav";
        if (format is not ("wav" or "pcm"))
        {
            throw new LlmException(LlmErrorKind.InvalidRequest, "Piper supports only WAV and PCM.", settings.ProviderName, model);
        }

        var body = new JsonObject { ["text"] = text };
        if (options?.Speed is { } speed)
        {
            if (!double.IsFinite(speed) || speed <= 0 || !double.IsFinite(1 / speed))
            {
                throw new LlmException(LlmErrorKind.InvalidRequest, "Piper speed must be positive and finite.", settings.ProviderName, model);
            }

            body["length_scale"] = 1 / speed;
        }

        using var request = settings.CreateRequest("synthesize", body.ToJsonString());
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;
        using var response = await ProviderHttp.SendAsync(http, request, settings.RequestTimeout, settings.ProviderName, model, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // The server may repeat the input text in an error; the status code alone is enough for diagnosis and routing.
            throw new LlmException(ProviderHttp.KindForStatus((int)response.StatusCode),
                $"Piper HTTP {(int)response.StatusCode}.", settings.ProviderName, model, (int)response.StatusCode,
                retryAfter: ProviderHttp.RetryAfter(response.Headers));
        }

        var bytes = await ReadBoundedBytesAsync(response, settings.RequestTimeout, settings.ProviderName, model, cancellationToken).ConfigureAwait(false);
        PcmAudio pcm;
        try
        {
            pcm = SpeechAudio.ReadWav(bytes);
            if (pcm.Data.Length == 0 || pcm.Channels != 1) throw new FormatException("Piper requires a non-empty mono WAV.");
        }
        catch (FormatException ex)
        {
            // ServerError instead of Unknown, so that SpeechRunner can retry or switch providers.
            throw new LlmException(LlmErrorKind.ServerError, "Piper did not return a valid PCM16 WAV.", settings.ProviderName, model, innerException: ex);
        }

        return new TextToSpeechResponse([new DataContent(format == "pcm" ? pcm.Data : bytes,
            format == "pcm" ? SpeechAudio.PcmMediaType(pcm.SampleRate) : "audio/wav")])
        {
            ModelId = model,
            Usage = new UsageDetails
            {
                AdditionalCounts = new() { [ZiarnoKeys.AudioDurationMs] = (long)pcm.Duration.TotalMilliseconds, [ZiarnoKeys.Characters] = text.Length },
            },
        };
    }

    public async IAsyncEnumerable<TextToSpeechResponseUpdate> GetStreamingAudioAsync(string text, TextToSpeechOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetAudioAsync(text, options, cancellationToken).ConfigureAwait(false);
        foreach (var update in response.ToTextToSpeechResponseUpdates()) yield return update;
    }

    internal static async Task<byte[]> ReadBoundedBytesAsync(
        HttpResponseMessage response, TimeSpan limit, string provider, string model, CancellationToken cancellationToken, int maxBytes = MaxWavBytes)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (response.Content.Headers.ContentLength is { } declared && declared > maxBytes)
        {
            throw new LlmException(LlmErrorKind.ServerError, $"Piper returned a WAV exceeding the limit of {maxBytes} bytes.", provider, model);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        try
        {
            using var bounded = new BoundedWavBufferStream(maxBytes, provider, model);
            await response.Content.CopyToAsync(bounded, timeout.Token).ConfigureAwait(false);
            return bounded.ToArray();
        }
        catch (LlmException)
        {
            throw;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LlmException(LlmErrorKind.Timeout, "Piper timed out while the WAV was being read.", provider, model, innerException: ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException("Reading the WAV from Piper was canceled.", ex, cancellationToken);
            }

            if (timeout.IsCancellationRequested)
            {
                throw new LlmException(LlmErrorKind.Timeout, "Piper timed out while the WAV was being read.", provider, model, innerException: ex);
            }

            throw new LlmException(LlmErrorKind.Unavailable, "Piper interrupted the WAV read.", provider, model, innerException: ex);
        }
    }

    private sealed class BoundedWavBufferStream(int maxBytes, string provider, string model) : Stream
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
                throw new LlmException(LlmErrorKind.ServerError, $"Piper returned a WAV exceeding the limit of {maxBytes} bytes.", provider, model);
            }

            _buffer.Write(buffer);
            _written += buffer.Length;
        }

        public override void WriteByte(byte value)
        {
            if (_written >= maxBytes)
            {
                throw new LlmException(LlmErrorKind.ServerError, $"Piper returned a WAV exceeding the limit of {maxBytes} bytes.", provider, model);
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

    public object? GetService(Type serviceType, object? serviceKey = null) => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
    public void Dispose() { }
}
