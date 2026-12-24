using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Google;

/// <summary>
/// Images with Gemini Image models: <c>generateContent</c> with <c>responseModalities: ["IMAGE"]</c> and <c>imageConfig</c>
/// (<c>aspectRatio</c>, <c>imageSize</c>, <c>imageOutputOptions</c>). For an edit, the source images are <c>inlineData</c> parts before
/// the description (Gemini edits natively, without a mask). One image per request (for more, Ziarno sends several requests). Works with
/// Vertex (ADC) or the Gemini API (key). As of November 2026 Vertex offers gemini-3.1-flash-image, gemini-3.1-flash-lite-image
/// and gemini-3-pro-image; Imagen 4 returns a 404 (the publisher's model list shows only Gemini Image models).
/// </summary>
internal sealed class GeminiImageGenerator(GeminiSpeechEndpoint endpoint, IHttpClientFactory httpClientFactory) : IImageGenerator, IImageModelProbe
{
    public async Task<ImageGenerationResponse> GenerateAsync(
        ImageGenerationRequest request, ImageGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var model = options?.ModelId ?? throw new ArgumentException("Ziarno.Google: the image model (ModelId) is missing.", nameof(options));
        var z = options as ZiarnoImageGenerationOptions ?? new ZiarnoImageGenerationOptions { ImageSize = options.ImageSize, MediaType = options.MediaType };
        var originals = (request.OriginalImages ?? []).Select(o => o as DataContent
            ?? throw new ArgumentException("Ziarno.Google: an image to edit must be a DataContent with bytes.", nameof(request))).ToList();
        var payload = await endpoint.PostAsync(httpClientFactory, model, Body(request.Prompt ?? "", z, originals), cancellationToken).ConfigureAwait(false);
        return ProviderHttp.ParseJson(payload, endpoint.ProviderName, model, root => Parse(root, endpoint.ProviderName, model));
    }

    private static readonly JsonSerializerOptions RelaxedJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Request body (no network access, so tests can use it).</summary>
    internal static string Body(string prompt, ZiarnoImageGenerationOptions options, IReadOnlyList<DataContent> originals)
    {
        var parts = new JsonArray();
        foreach (var image in originals)
        {
            parts.AddNode(new JsonObject
            {
                ["inlineData"] = new JsonObject
                {
                    ["mimeType"] = ImageSizes.SniffMediaType(image.Data.Span) ?? image.MediaType?.Split(';')[0].Trim() ?? "image/png",
                    ["data"] = Convert.ToBase64String(image.Data.Span),
                },
            });
        }

        parts.AddNode(new JsonObject { ["text"] = prompt });
        var config = new JsonObject();
        if (AspectRatio(options) is { } aspect)
        {
            config["aspectRatio"] = aspect;
        }

        if (options.Resolution is { Length: > 0 } resolution)
        {
            config["imageSize"] = resolution.Trim().ToUpperInvariant();
        }

        if (ImageSizes.NormalizeFormat(options.MediaType) is { } format)
        {
            var output = new JsonObject { ["mimeType"] = ImageSizes.MediaTypeFor(format) };
            if (format == "jpeg" && options.Compression is int compression)
            {
                output["compressionQuality"] = Math.Clamp(compression, 0, 100);
            }

            config["imageOutputOptions"] = output;
        }

        var generation = new JsonObject { ["responseModalities"] = new JsonArray().AddNode(JsonValue.Create("IMAGE")) };
        if (config.Count > 0)
        {
            generation["imageConfig"] = config;
        }

        var contents = new JsonArray();
        contents.AddNode(new JsonObject { ["role"] = "user", ["parts"] = parts });
        // Relaxed escaping: the base64 of the source images keeps a plain "+" instead of an escape sequence (an edit request is a few percent smaller).
        return new JsonObject { ["contents"] = contents, ["generationConfig"] = generation }.ToJsonString(RelaxedJson);
    }

    /// <summary>Aspect ratio for Gemini: a listed one is used directly, another one or a size in pixels maps to the nearest listed one; with neither, the model's default.</summary>
    internal static string? AspectRatio(ZiarnoImageGenerationOptions options)
    {
        if (options.ImageSize is { Width: > 0, Height: > 0 } size)
        {
            return ImageSizes.NearestGeminiAspectRatio((double)size.Width / size.Height);
        }

        if (options.AspectRatio is { Length: > 0 } aspect && ImageSizes.TryParseAspectRatio(aspect, out var ratio))
        {
            var trimmed = aspect.Trim();
            return ImageSizes.GeminiAspectRatios.Contains(trimmed) ? trimmed : ImageSizes.NearestGeminiAspectRatio(ratio);
        }

        return null;
    }

    /// <summary>Response → images (<c>inlineData</c> parts), model text, and usage split into text and images.</summary>
    internal static ImageGenerationResponse Parse(JsonElement root, string provider, string model)
    {
        var usage = root.TryGetProperty("usageMetadata", out var reported) && reported.ValueKind == JsonValueKind.Object ? Usage(reported) : null;
        try
        {
            return new ImageGenerationResponse(Contents(root, provider, model)) { Usage = usage };
        }
        catch (Exception ex)
        {
            BilledUsage.Attach(ex, usage);   // a response without a readable image is billed as well
            throw;
        }
    }

    private static List<AIContent> Contents(JsonElement root, string provider, string model)
    {
        GeminiParser.ThrowIfError(root, provider, model);
        var candidate = GeminiParser.Candidate(root)
            ?? throw new LlmException(LlmErrorKind.ServerError, $"{provider} ({model}): the response has no candidate.", provider, model);

        // The reason comes before the content: an image cut off by the output limit, by a filter or on the provider's side is an error, not a result.
        var finish = GeminiParser.Str(candidate, "finishReason");
        if (finish is { Length: > 0 } and not "STOP")
        {
            throw new LlmException(
                finish == "MAX_TOKENS" ? LlmErrorKind.OutputTruncated : GeminiParser.IsSafety(finish) ? LlmErrorKind.ContentFiltered : LlmErrorKind.ServerError,
                $"{provider} ({model}): the image was not generated or was cut off (finishReason {finish}).", provider, model, providerCode: finish);
        }

        var contents = new List<AIContent>();
        if (candidate.TryGetProperty("content", out var content) && content.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in parts.EnumerateArray())
            {
                if (part.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True)
                {
                    continue;   // thinking drafts (gemini-3-pro-image) are not the result
                }

                if (part.TryGetProperty("inlineData", out var inline) && GeminiParser.Str(inline, "data") is { Length: > 0 } data)
                {
                    byte[] bytes;
                    try
                    {
                        bytes = Convert.FromBase64String(data);
                    }
                    catch (FormatException ex)
                    {
                        throw new LlmException(LlmErrorKind.ServerError, $"{provider} ({model}): corrupted image in the response.", provider, model, innerException: ex);
                    }

                    contents.Add(new DataContent(bytes, ImageSizes.SniffMediaType(bytes) ?? GeminiParser.Str(inline, "mimeType") ?? "image/png"));
                }
                else if (GeminiParser.Str(part, "text") is { Length: > 0 } text)
                {
                    contents.Add(new TextContent(text));
                }
            }
        }

        if (!contents.OfType<DataContent>().Any())
        {
            throw new LlmException(
                LlmErrorKind.ServerError,
                $"{provider} ({model}): the model returned no image (finishReason {finish ?? "none"}{(contents.Count == 0 ? "" : ", only text")}).",
                provider, model, providerCode: finish);
        }

        return contents;
    }

    /// <summary>
    /// Usage: text and image input (<c>promptTokensDetails</c>), image output (<c>candidatesTokensDetails</c>), thoughts. When the output is
    /// not broken down, the whole <c>candidatesTokenCount</c> counts as image; otherwise the image would be billed at the cheaper text rate.
    /// </summary>
    internal static UsageDetails Usage(JsonElement usage)
    {
        var details = GeminiParser.Usage(usage);
        details.InputTextTokenCount = Modality(usage, "promptTokensDetails", "TEXT");
        details.AdditionalCounts ??= [];
        details.AdditionalCounts[ZiarnoKeys.ImageInputTokens] = Modality(usage, "promptTokensDetails", "IMAGE") ?? 0;
        details.AdditionalCounts[ZiarnoKeys.ImageOutputTokens] =
            Modality(usage, "candidatesTokensDetails", "IMAGE") ?? GeminiParser.Long(usage, "candidatesTokenCount") ?? 0;
        return details;
    }

    private static long? Modality(JsonElement usage, string field, string modality)
    {
        if (!usage.TryGetProperty(field, out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        long? total = null;
        foreach (var item in list.EnumerateArray())
        {
            if (GeminiParser.Str(item, "modality") == modality)
            {
                total = (total ?? 0) + (GeminiParser.Long(item, "tokenCount") ?? 0);
            }
        }

        return total;
    }

    /// <summary>
    /// Free check: <c>countTokens</c> on the image model with a single word. It proves the credentials (ADC or key), the project, access to
    /// the model in the location and (Vertex) that billing is enabled. Measured in November 2026 on Vertex: gemini-3.1-flash-image and
    /// -lite-image returned 200 (1 token), a non-existent model 404, and a project with closed billing 403 "requires billing to be enabled".
    /// The Gemini API returned 200 or 404. The check does not generate an image.
    /// </summary>
    public async Task ProbeAsync(string modelId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        const string body = """{"contents":[{"role":"user","parts":[{"text":"Check."}]}]}""";
        var payload = await endpoint.PostAsync(httpClientFactory, modelId, body, cancellationToken, "countTokens").ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("totalTokens", out _))
            {
                throw new LlmException(LlmErrorKind.ServerError, $"{endpoint.ProviderName} ({modelId}): countTokens returned no totalTokens.", endpoint.ProviderName, modelId);
            }
        }
        catch (JsonException ex)
        {
            throw ProviderHttp.InvalidJson("the countTokens response", payload.Length, ex, endpoint.ProviderName, modelId);
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}
