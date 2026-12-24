namespace Ziarno;

/// <summary>
/// Images: generation and editing tasks (<c>Ziarno:Images:Tasks</c>), separate from chat, voice and speech because their settings
/// differ (size, aspect ratio, quality, format). Models come from the same <c>Ziarno:Models</c> catalog; the pattern is the same as in
/// <c>Ziarno:Speech</c> and <c>Ziarno:Realtime:Tasks</c>.
/// </summary>
public sealed class ImagesOptions
{
    /// <summary>Image tasks (<c>ai.Images("poster")</c>).</summary>
    public Dictionary<string, ImageTaskOptions> Tasks { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// An image task: the model, the fallback models (the whole request is produced by one model; after a failure it starts over on the
/// next one) and the image settings. Code can override the size, count and format through <c>ImageGenerationOptions</c>, and the rest
/// through <see cref="ZiarnoImageGenerationOptions"/>.
/// </summary>
public sealed class ImageTaskOptions
{
    /// <summary>Model alias from <c>Ziarno:Models</c> (e.g. <c>gpt-image-2</c> on OpenAI, <c>gpt-image-1.5-eu</c> on Azure, <c>gemini-3.1-flash-image</c> on Vertex).</summary>
    public string Model { get; set; } = "";

    /// <summary>Fallback models, in order (outage, limit, missing credentials, timeout).</summary>
    public List<string> Fallback { get; set; } = [];

    /// <summary>
    /// Size in pixels as <c>WIDTHxHEIGHT</c> (e.g. <c>1536x1024</c>, a 3:2 poster) or <c>auto</c>. OpenAI receives it as is; Gemini
    /// receives the closest aspect ratio from its own list. Takes precedence over <see cref="AspectRatio"/>.
    /// </summary>
    public string? Size { get; set; }

    /// <summary>
    /// Aspect ratio: <c>3:2</c>, <c>1:1</c>, <c>2:3</c>, <c>16:9</c>… (used when <see cref="Size"/> is not set). Gemini receives it as is
    /// (<c>imageConfig.aspectRatio</c>); OpenAI receives the closest standard size (1024x1024, 1536x1024, 1024x1536).
    /// </summary>
    public string? AspectRatio { get; set; }

    /// <summary>
    /// Quality: <c>low</c>, <c>medium</c>, <c>high</c>, <c>auto</c> (gpt-image-2.5/2.6 also <c>xhigh</c>, <c>max</c>). It controls the
    /// number of image tokens and therefore the cost (gpt-image-2, 1024x1024: low is 196 tokens ≈ USD 0.006). Providers without a quality
    /// setting (Gemini) ignore it.
    /// </summary>
    public string? Quality { get; set; }

    /// <summary>Gemini resolution (<c>imageConfig.imageSize</c>): <c>512</c>, <c>1K</c>, <c>2K</c>, <c>4K</c>. OpenAI ignores it (<see cref="Size"/> decides).</summary>
    public string? Resolution { get; set; }

    /// <summary>Output format: <c>png</c> (the OpenAI default), <c>jpeg</c>, <c>webp</c>. Not set: the provider's default format.</summary>
    public string? OutputFormat { get; set; }

    /// <summary>Compression 0–100 for <c>jpeg</c> and <c>webp</c> (OpenAI <c>output_compression</c>).</summary>
    public int? Compression { get; set; }

    /// <summary>Background: <c>auto</c>, <c>opaque</c>, <c>transparent</c> (only providers that support a transparent background, with the png or webp format).</summary>
    public string? Background { get; set; }

    /// <summary>The provider's content filter: <c>auto</c> (default) or <c>low</c> (OpenAI <c>moderation</c>).</summary>
    public string? Moderation { get; set; }

    /// <summary>
    /// Fidelity to the source images when editing: <c>high</c> or <c>low</c> (OpenAI <c>input_fidelity</c>; gpt-image-1.5 and 1-mini.
    /// gpt-image-2 and newer always use high fidelity and do not accept this field). Not set: not sent.
    /// </summary>
    public string? InputFidelity { get; set; }

    /// <summary>Number of images (default 1). A provider that returns one image per request receives several requests in sequence.</summary>
    public int? Count { get; set; }

    /// <summary>Instructions (e.g. the illustration style) prepended to the description passed from code.</summary>
    public string? Instructions { get; set; }

    /// <summary>
    /// Timeout of a single request to the provider (replaces the provider's timeout; the default provider timeout is 600 s, and images take
    /// up to about 2 minutes). When it is exceeded, the next model is tried.
    /// </summary>
    public int? TimeoutSeconds { get; set; }

    /// <summary>
    /// Timeout for checking this task in <c>ai.CheckAsync()</c>. Takes precedence over the <c>timeout</c> argument of the call and over the
    /// computed one (like <c>Tasks:{t}:CheckTimeoutSeconds</c> for chat and the equivalent setting of speech tasks). Not set: computed.
    /// </summary>
    public int? CheckTimeoutSeconds { get; set; }

    /// <summary>
    /// Required data residency of the task (e.g. <c>eu</c>; <c>any</c> is an exception from <see cref="ComplianceOptions.Residency"/>).
    /// Applies to the primary and the fallback models, so photos sent for editing only reach models in that region.
    /// </summary>
    public string? Residency { get; set; }

    /// <summary>
    /// Sensitive data: like <see cref="TaskOptions.Sensitive"/>, the task may use only <see cref="ModelOptions.Local"/> models, fallback models
    /// included.
    /// </summary>
    public bool Sensitive { get; set; }
}
