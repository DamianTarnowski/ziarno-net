using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace Ziarno.Providers;

/// <summary>
/// Capabilities of a video provider: resolutions, aspect ratios, duration range, number of clips per request, start
/// frame and audio. Ziarno uses them to validate the task configuration at startup and skips models that do not support the request.
/// <paramref name="BilledByTokens"/> — the model is billed by video tokens (Gemini Omni: the output token price is enough); otherwise
/// the model's pricing must have a per-second rate for the requested resolution, or the configuration fails validation.
/// </summary>
[Experimental(ZiarnoDiagnostics.Video)]
[method: JsonConstructor]
public sealed record VideoCapabilities(
    IReadOnlyCollection<string> Resolutions,
    IReadOnlyCollection<string> AspectRatios,
    int MinDurationSeconds = 1,
    int MaxDurationSeconds = 60,
    int MaxVideosPerRequest = 1,
    bool StartImage = true,
    bool Audio = true,
    bool NegativePrompt = true,
    bool BilledByTokens = false)
{
    /// <summary>Allowed durations in seconds when the model does not accept every value of the range (Veo 3.1: 4, 6, 8); null — the whole range.</summary>
    public IReadOnlyCollection<int>? Durations { get; init; }

    internal bool AcceptsDuration(int seconds) =>
        seconds >= MinDurationSeconds && seconds <= MaxDurationSeconds && (Durations is null || Durations.Contains(seconds));

    /// <summary>Keeps the constructor signature from before token billing was added.</summary>
    public VideoCapabilities(
        IReadOnlyCollection<string> Resolutions,
        IReadOnlyCollection<string> AspectRatios,
        int MinDurationSeconds,
        int MaxDurationSeconds,
        int MaxVideosPerRequest,
        bool StartImage,
        bool Audio,
        bool NegativePrompt)
        : this(Resolutions, AspectRatios, MinDurationSeconds, MaxDurationSeconds, MaxVideosPerRequest,
            StartImage, Audio, NegativePrompt, BilledByTokens: false)
    {
    }

    /// <summary>Deconstructs the provider capabilities into the form from before token billing was added.</summary>
    public void Deconstruct(
        out IReadOnlyCollection<string> Resolutions,
        out IReadOnlyCollection<string> AspectRatios,
        out int MinDurationSeconds,
        out int MaxDurationSeconds,
        out int MaxVideosPerRequest,
        out bool StartImage,
        out bool Audio,
        out bool NegativePrompt) =>
        Deconstruct(out Resolutions, out AspectRatios, out MinDurationSeconds, out MaxDurationSeconds,
            out MaxVideosPerRequest, out StartImage, out Audio, out NegativePrompt, out _);
}

/// <summary>
/// The start request may have reached the provider, but its outcome is unknown (timeout after sending, connection lost during the
/// response, gateway 502/504, unreadable 200 response). A video provider throws this exception instead of a plain <see cref="LlmException"/>
/// so that Ziarno neither retries the start nor orders the clip from a fallback model — the paid operation may already be running.
/// </summary>
[Experimental(ZiarnoDiagnostics.Video)]
public sealed class VideoStartUncertainException(LlmException error)
    : Exception(error.Message, error)
{
    /// <summary>The transport or response error that left the start without an outcome.</summary>
    public LlmException Error { get; } = error;
}

/// <summary>Request to start video generation at the provider, after merging the options from code and the task configuration.</summary>
[Experimental(ZiarnoDiagnostics.Video)]
public sealed record ProviderVideoStartRequest(
    string ModelId,
    string Prompt,
    DataContent? StartImage,
    int DurationSeconds,
    string Resolution,
    string AspectRatio,
    bool? Audio,
    string? NegativePrompt,
    string? PersonGeneration,
    int? Seed,
    int Count);

/// <summary>Generated video clip returned by the provider.</summary>
[Experimental(ZiarnoDiagnostics.Video)]
public sealed record ProviderVideoClip(byte[] Data, string MediaType = "video/mp4");

/// <summary>State of a video generation operation at the provider.</summary>
[Experimental(ZiarnoDiagnostics.Video)]
public sealed record ProviderVideoState(
    string ProviderOperationId,
    VideoOperationStatus Status,
    IReadOnlyList<ProviderVideoClip>? Clips = null,
    UsageDetails? Usage = null,
    int FilteredCount = 0,
    LlmException? Error = null);

/// <summary>
/// Video generation provider: starting a long-running operation, checking its state, best-effort cancellation and a free
/// model availability probe for <c>ai.CheckAsync()</c>. HTTP and filter errors are <see cref="LlmException"/>.
/// </summary>
[Experimental(ZiarnoDiagnostics.Video)]
public interface IVideoProvider
{
    /// <summary>
    /// Orders video generation from the provider and returns the initial state of the operation. The start is not idempotent: an
    /// <see cref="LlmException"/> means that the provider definitely did not accept the request (error response, no connection before
    /// sending) — Ziarno may then retry (429, 503, no connection) or fail over to a fallback model. When the request may have been accepted
    /// but the outcome is unknown, throw <see cref="VideoStartUncertainException"/>: no retry and no fallback model.
    /// </summary>
    Task<ProviderVideoState> StartAsync(ProviderVideoStartRequest request, CancellationToken cancellationToken);

    /// <summary>Fetches the current state of a long-running operation at the provider.</summary>
    Task<ProviderVideoState> GetAsync(string providerOperationId, string modelId, CancellationToken cancellationToken);

    /// <summary>Checks the credentials and model availability free of charge, without generating a video.</summary>
    Task ProbeAsync(string modelId, CancellationToken cancellationToken);

    /// <summary>
    /// Asks the provider to cancel a running operation, best effort (Ziarno calls this when the caller gives up during
    /// <c>GenerateVideoAsync</c>). True — the provider accepted the request (the operation may still complete and be billed);
    /// false — the provider or model cannot cancel (the default).
    /// </summary>
    Task<bool> CancelAsync(string providerOperationId, string modelId, CancellationToken cancellationToken) => Task.FromResult(false);
}
