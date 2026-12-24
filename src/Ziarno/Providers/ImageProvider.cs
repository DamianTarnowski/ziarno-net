namespace Ziarno.Providers;

/// <summary>
/// What an image provider can do — Ziarno uses it to validate the configuration at startup, to skip models in the route that cannot
/// satisfy the request (editing, mask, transparent background), and to split a larger number of images into several requests.
/// </summary>
/// <param name="Formats">Output formats (<c>png</c>, <c>jpeg</c>, <c>webp</c>).</param>
/// <param name="MaxImagesPerRequest">Maximum number of images in one request (OpenAI <c>n</c> up to 10; Gemini — one image per request).</param>
/// <param name="Edit">Whether it edits images passed in <c>ImageGenerationRequest.OriginalImages</c>.</param>
/// <param name="Mask">Whether it accepts an edit mask (<see cref="ZiarnoImageGenerationOptions.Mask"/>).</param>
/// <param name="TransparentBackground">Whether it can produce a transparent background (<c>Background: transparent</c>).</param>
/// <param name="MaxInputImages">Maximum number of source images in one edit.</param>
/// <param name="Quality">Whether it accepts a quality (<c>low</c>/<c>medium</c>/<c>high</c>…) — otherwise the task's quality is ignored.</param>
/// <param name="Resolution">Whether it accepts a resolution (<c>1K</c>/<c>2K</c>/<c>4K</c>, Gemini) — otherwise it is ignored.</param>
/// <param name="ExactSize">
/// Whether it returns exactly the requested size in pixels (OpenAI does). Gemini Image receives only the aspect ratio and resolution and
/// picks the pixels itself (for example 1264×848 for 3:2 at 1K) — a task with an exact <c>Size</c> on such a model produces a startup warning.
/// </param>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed record ImageCapabilities(
    IReadOnlyCollection<string> Formats,
    int MaxImagesPerRequest = 1,
    bool Edit = false,
    bool Mask = false,
    bool TransparentBackground = false,
    int MaxInputImages = 1,
    bool Quality = false,
    bool Resolution = false,
    bool ExactSize = true);

/// <summary>
/// Free check of access to an image model without generating anything — for <c>ai.CheckAsync()</c>. The provider's generator exposes it
/// through <c>GetService(typeof(IImageModelProbe))</c>; a provider without such a check is verified with one low-quality image
/// (paid). The check must prove the key and access to the model (Azure: the deployment) and, if the provider reveals it, the
/// billing state, and must cost nothing.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
public interface IImageModelProbe
{
    /// <summary>Checks the model; a failure (key, missing model or deployment, billing, network) is an <see cref="LlmException"/>.</summary>
    /// <param name="modelId">The provider's model identifier (Azure: the deployment name).</param>
    /// <param name="cancellationToken">Cancellation (timeout of the check).</param>
    Task ProbeAsync(string modelId, CancellationToken cancellationToken);
}
