using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace Ziarno;

/// <summary>State of a long-running video generation operation.</summary>
[Experimental(ZiarnoDiagnostics.Video)]
public enum VideoOperationStatus
{
    /// <summary>Queued at the provider.</summary>
    Queued,

    /// <summary>Generation in progress.</summary>
    InProgress,

    /// <summary>Completed: the clips are ready in <see cref="VideoOperation.Result"/>.</summary>
    Completed,

    /// <summary>Failed: the cause is in <see cref="VideoOperation.ErrorMessage"/> and <see cref="VideoOperation.ErrorKind"/>.</summary>
    Failed,
}

/// <summary>
/// Video generation request: a scene description and optionally a start frame (<see cref="OriginalMedia"/> as
/// <see cref="DataContent"/> with the image bytes; Ziarno does not download external URLs).
/// </summary>
[Experimental(ZiarnoDiagnostics.Video)]
public sealed class VideoGenerationRequest
{
    public VideoGenerationRequest(string prompt, IReadOnlyList<AIContent>? originalMedia = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        Prompt = prompt;
        OriginalMedia = originalMedia;
    }

    /// <summary>Description of the scene to generate.</summary>
    public string Prompt { get; }

    /// <summary>Optional input media (the first <see cref="DataContent"/> image is used as the first frame of the video).</summary>
    public IReadOnlyList<AIContent>? OriginalMedia { get; }
}

/// <summary>Options of a single video generation call; they override the settings of the <c>Ziarno:Video:Tasks</c> task.</summary>
[Experimental(ZiarnoDiagnostics.Video)]
public sealed class VideoGenerationOptions
{
    /// <summary>Clip duration as a <see cref="TimeSpan"/> (rounded to whole seconds; takes precedence over <see cref="DurationSeconds"/>).</summary>
    public TimeSpan? Duration { get; set; }

    /// <summary>Clip duration in seconds.</summary>
    public int? DurationSeconds { get; set; }

    /// <summary>Resolution (<c>360p</c>, <c>480p</c>, <c>720p</c>, <c>1080p</c>, <c>4K</c>).</summary>
    public string? Resolution { get; set; }

    /// <summary>Aspect ratio (<c>16:9</c>, <c>9:16</c>, <c>4:3</c>, <c>3:4</c>, <c>1:1</c>).</summary>
    public string? AspectRatio { get; set; }

    /// <summary>Whether to generate audio in the clip. Gemini Omni has no such parameter: false adds a request for silence to the prompt.</summary>
    public bool? Audio { get; set; }

    /// <summary>What to avoid in the frame (for example text or watermarks).</summary>
    public string? NegativePrompt { get; set; }

    /// <summary>Policy for generating people (<c>dont_allow</c>, <c>allow_adult</c>, <c>allow_all</c>). For Gemini Omni this is a request in the prompt, not a block.</summary>
    public string? PersonGeneration { get; set; }

    /// <summary>Random seed (for models that support repeatability, for example Veo).</summary>
    public int? Seed { get; set; }

    /// <summary>Number of clips to generate (1–4).</summary>
    public int? Count { get; set; }

    /// <summary>Additional instruction prepended to the scene description.</summary>
    public string? Instructions { get; set; }

    /// <summary>Interval between state polls in <see cref="IZiarnoVideoGenerator.GenerateVideoAsync"/>.</summary>
    public TimeSpan? PollInterval { get; set; }

    /// <summary>Additional properties passed by the application.</summary>
    public AdditionalPropertiesDictionary? AdditionalProperties { get; set; }
}

/// <summary>
/// Result of a completed video generation: MP4 clips marked as AI-generated content (<see cref="ZiarnoKeys.AiGenerated"/>),
/// with the settled usage and cost.
/// </summary>
[Experimental(ZiarnoDiagnostics.Video)]
public sealed record VideoGenerationResult(
    IReadOnlyList<DataContent> Videos,
    string ModelAlias,
    string Provider,
    string ModelId,
    int DurationSeconds,
    string Resolution,
    bool WithAudio,
    UsageDetails? Usage,
    decimal? Cost,
    string? Currency,
    int FilteredCount = 0)
{
    /// <summary>The first generated clip.</summary>
    public DataContent PrimaryVideo => Videos[0];
}

/// <summary>
/// State of a video generation operation. <see cref="OperationId"/> (<c>zv1:…</c>) is a durable handle that contains the task, the model,
/// the provider's operation identifier, the payer and the state of the durable budget reservation. It can be stored in a database and
/// used to collect the result after a process restart through <see cref="IZiarnoVideoGenerator.GetVideoAsync"/>.
/// </summary>
[Experimental(ZiarnoDiagnostics.Video)]
public sealed record VideoOperation(
    string OperationId,
    string ProviderOperationId,
    string Task,
    string ModelAlias,
    string Provider,
    string ModelId,
    VideoOperationStatus Status,
    VideoGenerationResult? Result = null,
    string? ErrorMessage = null,
    LlmErrorKind? ErrorKind = null)
{
    public bool IsCompleted => Status is VideoOperationStatus.Completed or VideoOperationStatus.Failed;
}

/// <summary>
/// Video clip generator of a Ziarno task (<c>ai.Video("clip")</c>): both a full call with waiting, progress and failover of the whole
/// request (<see cref="GenerateVideoAsync"/>), and background work on durable handles
/// (<see cref="StartVideoAsync"/> + <see cref="GetVideoAsync"/>). The generator of a task is shared by all callers, so disposing it does
/// nothing.
/// </summary>
[Experimental(ZiarnoDiagnostics.Video)]
public interface IZiarnoVideoGenerator : IDisposable
{
    /// <summary>Starts video generation in the background, reserves a durable budget and returns a durable operation handle (<c>zv1:…</c>).</summary>
    Task<VideoOperation> StartVideoAsync(
        VideoGenerationRequest request,
        VideoGenerationOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks the state of the operation behind the durable handle <paramref name="operationId"/>; on completion it settles the budget and
    /// writes the usage record exactly once (across processes this requires a durable budget store shared by them). Only the payer that
    /// started the operation can collect it (<see cref="UnauthorizedAccessException"/> for a different or missing payer). The operation is
    /// polled and priced as the model and rates it was started with, also when the alias has changed since. A failed operation costs the usage
    /// that the provider reported with it. A process without the budget that holds the reservation gets an <see cref="LlmException"/> with
    /// <see cref="LlmException.PendingOperationId"/>, and the clip can be collected later. The handle is not signed: do not accept it from a
    /// client without your own access control.
    /// </summary>
    Task<VideoOperation> GetVideoAsync(
        string operationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Generates a video from start to finish, polling and reporting progress. A fallback model receives the request only when the provider
    /// certainly did not accept the start or clearly reported that the operation failed. After a timeout or a permanent polling error it
    /// throws <see cref="LlmException"/> with <see cref="LlmException.PendingOperationId"/> (collect the clip later through
    /// <see cref="GetVideoAsync"/>).
    /// </summary>
    Task<VideoGenerationResult> GenerateVideoAsync(
        VideoGenerationRequest request,
        VideoGenerationOptions? options = null,
        IProgress<VideoOperation>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Route metadata or internal services of the generator.</summary>
    object? GetService(Type serviceType, object? serviceKey = null);
}

internal sealed record VideoHandlePayload(
    [property: JsonPropertyName("t")] string Task,
    [property: JsonPropertyName("m")] string ModelAlias,
    [property: JsonPropertyName("op")] string ProviderOperationId,
    [property: JsonPropertyName("dur")] int DurationSeconds,
    [property: JsonPropertyName("res")] string Resolution,
    [property: JsonPropertyName("aud")] bool Audio,
    [property: JsonPropertyName("cnt")] int Count,
    [property: JsonPropertyName("ts")] long StartedUnixMs,
    [property: JsonPropertyName("ten")] string? Tenant,
    [property: JsonPropertyName("usr")] string? User,
    [property: JsonPropertyName("est")] decimal EstimatedCost,
    [property: JsonPropertyName("cur")] string? Currency,
    [property: JsonPropertyName("bgt")] string? DurableBudget)
{
    /// <summary>The payer's cost scope (<see cref="Budgets.BudgetSubject.Scope"/>): the durable budget state is tied to it, and without it the reservation cannot be restored.</summary>
    [JsonPropertyName("scp")]
    public string? Scope { get; init; }

    /// <summary>Provider at which the operation was started (null in handles of an earlier format, together with the model and the price list).</summary>
    [JsonPropertyName("prv")]
    public string? Provider { get; init; }

    /// <summary>Provider model that started the operation.</summary>
    [JsonPropertyName("mid")]
    public string? ModelId { get; init; }

    /// <summary>Rates in effect when the operation started; null means the model had no price list.</summary>
    [JsonPropertyName("prc")]
    public ModelPricing? Pricing { get; init; }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, IgnoreReadOnlyProperties = true)]
[JsonSerializable(typeof(VideoHandlePayload))]
internal sealed partial class VideoHandleJsonContext : JsonSerializerContext;
