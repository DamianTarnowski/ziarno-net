namespace Ziarno;

/// <summary>
/// Video: clip generation tasks (<c>Ziarno:Video:Tasks</c>) with support for long-running background operations, durable handles
/// (<c>zv1:…</c>) and durable budget reservations. Models come from the shared <c>Ziarno:Models</c> catalog.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Video)]
public sealed class VideoOptions
{
    /// <summary>Video generation tasks (<c>ai.Video("clip")</c>).</summary>
    public Dictionary<string, VideoTaskOptions> Tasks { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Default interval between polls of a background operation in <c>GenerateVideoAsync</c> (in seconds; 5 s by default).</summary>
    public int PollIntervalSeconds { get; set; } = 5;

    /// <summary>
    /// How long the cost estimate of a video operation in progress counts against the budget limits (in seconds; 1800 s = 30 min by default).
    /// Must be at least as long as the <c>TimeoutSeconds</c> of every task (validated at startup). After this time, collecting the handle still
    /// charges the actual cost, exactly once when the budget store keeps a durable settlement marker.
    /// </summary>
    public int ReservationTtlSeconds { get; set; } = 1800;

    /// <summary>
    /// How many megabytes of completed clips the process keeps in memory, so that collecting the same handle again does not download them again
    /// (256 MB by default; 0 disables the clip cache). When space runs out, the oldest entries are dropped.
    /// </summary>
    public int ResultCacheMegabytes { get; set; } = 256;

    /// <summary>How long (in minutes) the process remembers completed clips (30 by default; 0 disables the clip cache).</summary>
    public int ResultCacheMinutes { get; set; } = 30;
}

/// <summary>
/// A video generation task: the primary model, the fallback models (failover of the whole clip after an outage or a limit) and the video
/// and audio parameters. Code can override the settings in <see cref="VideoGenerationOptions"/>.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Video)]
public sealed class VideoTaskOptions
{
    /// <summary>Model alias from <c>Ziarno:Models</c> (for example <c>gemini-omni-1.2-flash</c>, <c>veo-3.1-lite</c>).</summary>
    public string Model { get; set; } = "";

    /// <summary>Fallback models in the order in which they are tried.</summary>
    public List<string> Fallback { get; set; } = [];

    /// <summary>Clip duration in seconds (for example 4–15 for Gemini Omni, 4/6/8 for Veo 3.1; 4 by default).</summary>
    public int? DurationSeconds { get; set; }

    /// <summary>Resolution: <c>360p</c>, <c>480p</c>, <c>720p</c>, <c>1080p</c>, <c>4K</c> (<c>720p</c> by default).</summary>
    public string? Resolution { get; set; }

    /// <summary>Aspect ratio <c>width:height</c>, for example <c>16:9</c> (default) or <c>9:16</c>.</summary>
    public string? AspectRatio { get; set; }

    /// <summary>Whether to generate native audio together with the video (true by default when the provider supports it). Gemini Omni has no such parameter: false adds a request for silence to the prompt.</summary>
    public bool? Audio { get; set; }

    /// <summary>What to avoid in the frame (for example captions or logos; sent to providers that support <c>negativePrompt</c>, such as Veo 3.1).</summary>
    public string? NegativePrompt { get; set; }

    /// <summary>Policy for generating people (<c>dont_allow</c>, <c>allow_adult</c>, <c>allow_all</c>). For Gemini Omni this is a request in the prompt, not a block.</summary>
    public string? PersonGeneration { get; set; }

    /// <summary>Number of clips in one call (1 by default).</summary>
    public int? Count { get; set; }

    /// <summary>Fixed task instruction prepended to the scene description (for example an educational style, no text in the frame).</summary>
    public string? Instructions { get; set; }

    /// <summary>Timeout for generating a clip in <c>GenerateVideoAsync</c> (in seconds; 600 s by default).</summary>
    public int? TimeoutSeconds { get; set; }

    /// <summary>Timeout for checking the task in <c>ai.CheckAsync()</c> (in seconds).</summary>
    public int? CheckTimeoutSeconds { get; set; }

    /// <summary>Required data residency of the task (for example <c>eu</c> or <c>any</c>).</summary>
    public string? Residency { get; set; }

    /// <summary>
    /// Sensitive data: like <see cref="TaskOptions.Sensitive"/>, the task may use only <see cref="ModelOptions.Local"/> models, fallback models
    /// included.
    /// </summary>
    public bool Sensitive { get; set; }
}
