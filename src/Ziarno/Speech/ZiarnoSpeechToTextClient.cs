using System.Buffers;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Ziarno.Speech;

/// <summary>
/// Client of a transcription task: the recording is read once, up to a size limit (retries and failover send the same bytes), its type comes from the file
/// header, language and hint from the task (code can override them); failover to the next model, retries, budget, and a usage record with
/// the cost from tokens or from the audio duration.
/// </summary>
internal sealed class ZiarnoSpeechToTextClient(
    SpeechToTextTaskRoute route,
    Func<SpeechModelRoute, ISpeechToTextClient> providerClient,
    SpeechRunner runner,
    TimeProvider time,
    long maxAudioBytes = ZiarnoSpeechToTextClient.MaxAudioBytes) : ISpeechToTextClient
{
    /// <summary>The recording is held in memory; no provider accepts one of this size, so a longer stream is a mistake or an attack.</summary>
    internal const long MaxAudioBytes = 512L * 1024 * 1024;

    private readonly SpeechToTextClientMetadata _metadata = new("ziarno", null, route.Primary.ModelId);

    public async Task<SpeechToTextResponse> GetTextAsync(Stream audioSpeechStream, SpeechToTextOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(audioSpeechStream);
        runner.RequirePayer();
        var audio = await ReadAsync(audioSpeechStream, cancellationToken).ConfigureAwait(false);
        if (audio.Count == 0)
        {
            throw new ArgumentException("Ziarno: the recording to transcribe is empty.", nameof(audioSpeechStream));
        }

        // "application/octet-stream" (an upload of a browser or a proxy) says nothing about the recording.
        var mediaType = (options as ZiarnoSpeechToTextOptions)?.MediaType is { Length: > 0 } given && !string.IsNullOrWhiteSpace(given)
            && given.Split(';')[0].Trim().ToLowerInvariant() is not ("application/octet-stream" or "binary/octet-stream")
            ? given.Trim()
            : SpeechAudio.SniffMediaType(audio);
        var seconds = EstimateSeconds(audio, mediaType);
        LlmException? last = null;
        var order = runner.Order(route.Candidates);
        for (var i = 0; i < order.Count; i++)
        {
            var model = order[i];
            var started = time.GetTimestamp();
            using var activity = runner.StartActivity(model);
            Budgets.BudgetReservation? reservation = null;
            decimal settled = 0;
            UsageDetails? paid = null;
            try
            {
                reservation = await runner.ReserveAsync(model, () => new UsageDetails
                {
                    // Estimate: about 25 audio tokens per second (Gemini; OpenAI about 10) and a short output text.
                    InputTokenCount = (long)(seconds * 25),
                    InputAudioTokenCount = (long)(seconds * 25),
                    OutputTokenCount = (long)(seconds * 5),
                    AdditionalCounts = new() { [ZiarnoKeys.AudioDurationMs] = (long)(seconds * 1000) },
                }, cancellationToken).ConfigureAwait(false);
                var request = Options(model, options, mediaType);
                var client = providerClient(model);
                var response = await runner.WithRetriesAsync(
                    async c =>
                    {
                        using var stream = new MemoryStream(audio.Array!, audio.Offset, audio.Count, writable: false);
                        return await client.GetTextAsync(stream, request, c).ConfigureAwait(false);
                    },
                    i < order.Count - 1,
                    cancellationToken,
                    usage => paid = SpeechRunner.Sum(paid, usage)).ConfigureAwait(false);
                var audioMs = response.Usage?.AdditionalCounts?.TryGetValue(ZiarnoKeys.AudioDurationMs, out var ms) == true ? ms : (long)(seconds * 1000);

                // An attempt that was cut off and retried was also paid for; its usage goes to the same record.
                var record = await runner.SuccessAsync(model, paid is null ? response.Usage : SpeechRunner.Sum(paid, response.Usage), audioMs, time.GetElapsedTime(started), activity).ConfigureAwait(false);
                settled = record.Cost ?? 0;
                response.ModelId ??= model.ModelId;
                response.AdditionalProperties ??= [];
                response.AdditionalProperties[ZiarnoKeys.Model] = model.ModelAlias;
                response.AdditionalProperties[ZiarnoKeys.Provider] = model.Provider;
                if (record.Cost is { } cost)
                {
                    response.AdditionalProperties[ZiarnoKeys.Cost] = cost;
                    response.AdditionalProperties[ZiarnoKeys.Currency] = record.Currency;
                }

                return response;
            }
            catch (LlmException ex)
            {
                var failover = SpeechRunner.CanFailover(ex);
                settled = await runner.FailureAsync(model, ex, paid, time.GetElapsedTime(started), activity, failover).ConfigureAwait(false);
                if (!failover)
                {
                    throw;
                }

                last = ex;
            }
            catch (Exception ex) when (paid is not null)
            {
                // Cancellation or an unexpected error during a retry: the cut-off attempts are already paid for.
                settled = await runner.PaidFailureAsync(model, ex, paid, time.GetElapsedTime(started), activity).ConfigureAwait(false);
                throw;
            }
            finally
            {
                await runner.SettleAsync(reservation, settled).ConfigureAwait(false);
            }
        }

        throw last!;
    }

    /// <summary>Transcription without streaming: one update with the whole text.</summary>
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
        serviceKey is not null ? null
        : serviceType == typeof(SpeechToTextClientMetadata) ? _metadata
        : serviceType == typeof(SpeechToTextTaskRoute) ? route
        : serviceType.IsInstanceOfType(this) ? this
        : null;

    public void Dispose()
    {
    }

    private async Task<ArraySegment<byte>> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var known = stream.CanSeek ? Math.Max(0, stream.Length - stream.Position) : 0;
        ThrowIfTooLong(known);
        var audio = new MemoryStream((int)known);
        var chunk = ArrayPool<byte>.Shared.Rent(81_920);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                ThrowIfTooLong(audio.Length + read);
                audio.Write(chunk, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        return new ArraySegment<byte>(audio.GetBuffer(), 0, (int)audio.Length);

        void ThrowIfTooLong(long bytes)
        {
            if (bytes > maxAudioBytes)
            {
                throw new ArgumentException(
                    $"Ziarno: the recording to transcribe is longer than {maxAudioBytes} bytes; split it into parts.", "audioSpeechStream");
            }
        }
    }

    private ZiarnoSpeechToTextOptions Options(SpeechModelRoute model, SpeechToTextOptions? code, string mediaType)
    {
        var z = code as ZiarnoSpeechToTextOptions;
        return new ZiarnoSpeechToTextOptions
        {
            ModelId = model.ModelId,
            SpeechLanguage = code?.SpeechLanguage ?? route.Settings.Language,
            TextLanguage = code?.TextLanguage,
            SpeechSampleRate = code?.SpeechSampleRate,
            AdditionalProperties = code?.AdditionalProperties?.Clone(),
            RawRepresentationFactory = code?.RawRepresentationFactory,
            MediaType = mediaType,
            Prompt = z?.Prompt ?? route.Settings.Prompt,
            Reasoning = z?.Reasoning ?? model.Reasoning,
        };
    }

    /// <summary>Recording duration for the budget estimate: from the WAV header, and for compressed formats at about 16 kB/s (128 kbit/s).</summary>
    private static double EstimateSeconds(ReadOnlySpan<byte> audio, string mediaType)
    {
        if (SpeechAudio.Extension(mediaType) == "wav")
        {
            try
            {
                return SpeechAudio.WavDuration(audio).TotalSeconds;
            }
            catch (FormatException)
            {
            }
        }

        return audio.Length / 16_000.0;
    }
}
