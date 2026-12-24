using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.OpenAI;

/// <summary>
/// OpenAI / Azure OpenAI images: <c>POST /images/generations</c> (JSON) and <c>POST /images/edits</c> (multipart: source images
/// as <c>image</c> or <c>image[]</c>, optional mask). Azure uses the same shape under <c>/openai/v1/images/...</c> with the
/// deployment name in <c>model</c>. Images always arrive as base64 (<c>b64_json</c>) because gpt-image models do not return URLs.
/// Usage comes from the response: input text and image tokens (<c>input_tokens_details</c>) and output image tokens
/// (<c>output_tokens_details</c>).
/// </summary>
internal sealed class OpenAIImageGenerator(OpenAISettings settings, IHttpClientFactory httpClientFactory) : IImageGenerator, IImageModelProbe
{
    public async Task<ImageGenerationResponse> GenerateAsync(
        ImageGenerationRequest request, ImageGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var model = options?.ModelId ?? throw new ArgumentException("Ziarno.OpenAI: missing image model (ModelId).", nameof(options));
        var z = options as ZiarnoImageGenerationOptions ?? new ZiarnoImageGenerationOptions { Count = options.Count, ImageSize = options.ImageSize, MediaType = options.MediaType };
        var originals = (request.OriginalImages ?? []).Select(o => o as DataContent
            ?? throw new ArgumentException("Ziarno.OpenAI: an image to edit must be a DataContent with bytes.", nameof(request))).ToList();
        using var http = await (originals.Count == 0
            ? settings.CreateRequestAsync("images/generations", GenerationBody(request.Prompt ?? "", model, z), stream: false, cancellationToken)
            : settings.CreateRequestAsync(HttpMethod.Post, "images/edits", EditForm(request.Prompt ?? "", model, z, originals), cancellationToken))
            .ConfigureAwait(false);
        var client = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        client.Timeout = Timeout.InfiniteTimeSpan;
        using var response = await ProviderHttp.SendAsync(client, http, settings.RequestTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        var payload = await ProviderHttp.ReadStringAsync(response, settings.RequestTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw OpenAIErrors.FromHttp((int)response.StatusCode, response.Headers, payload, settings.ProviderName, model);
        }

        return Parse(payload, settings.ProviderName, model);
    }

    /// <summary>Body of the generation request (no network access, so it can be tested).</summary>
    internal static string GenerationBody(string prompt, string model, ZiarnoImageGenerationOptions options)
    {
        var body = new JsonObject { ["model"] = model, ["prompt"] = prompt };
        foreach (var (name, value) in Fields(options))
        {
            body[name] = value;
        }

        return body.ToJsonString();
    }

    /// <summary>Edit form (no network access, so it can be tested): the generation fields plus source images and the mask as files.</summary>
    internal static MultipartFormDataContent EditForm(string prompt, string model, ZiarnoImageGenerationOptions options, IReadOnlyList<DataContent> originals)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(model), "model" },
            { new StringContent(prompt), "prompt" },
        };
        foreach (var (name, value) in Fields(options))
        {
            form.Add(new StringContent(value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString()), name);
        }

        if (options.InputFidelity is { Length: > 0 } fidelity)
        {
            form.Add(new StringContent(fidelity), "input_fidelity");
        }

        // One image goes in the "image" field (the form Azure accepts); several go in "image[]" (OpenAI: the mask applies to the first image).
        var field = originals.Count == 1 ? "image" : "image[]";
        for (var i = 0; i < originals.Count; i++)
        {
            form.Add(File(originals[i]), field, $"image{i + 1}.{Extension(originals[i])}");
        }

        if (options.Mask is { } mask)
        {
            form.Add(File(mask), "mask", "mask." + Extension(mask));
        }

        return form;
    }

    /// <summary>Fields shared by both requests: count, size, quality, background, format, compression, content filter.</summary>
    private static List<(string Name, JsonNode Value)> Fields(ZiarnoImageGenerationOptions options)
    {
        var fields = new List<(string, JsonNode)>();
        if (options.Count is int count)
        {
            fields.Add(("n", JsonValue.Create(count)));
        }

        if (Size(options) is { } size)
        {
            fields.Add(("size", JsonValue.Create(size)));
        }

        if (options.Quality is { Length: > 0 } quality)
        {
            fields.Add(("quality", JsonValue.Create(quality)));
        }

        if (options.Background is { Length: > 0 } background)
        {
            fields.Add(("background", JsonValue.Create(background)));
        }

        if (ImageSizes.NormalizeFormat(options.MediaType) is { } format)
        {
            fields.Add(("output_format", JsonValue.Create(format)));
        }

        if (options.Compression is int compression)
        {
            fields.Add(("output_compression", JsonValue.Create(Math.Clamp(compression, 0, 100))));
        }

        if (options.Moderation is { Length: > 0 } moderation)
        {
            fields.Add(("moderation", JsonValue.Create(moderation)));
        }

        return fields;
    }

    /// <summary>Size for OpenAI: the explicit one, or the closest standard size for the aspect ratio (1024x1024, 1536x1024, 1024x1536); with neither, the model default.</summary>
    internal static string? Size(ZiarnoImageGenerationOptions options) =>
        options.ImageSize is { Width: > 0, Height: > 0 } size ? string.Create(CultureInfo.InvariantCulture, $"{size.Width}x{size.Height}")
        : options.AspectRatio is { Length: > 0 } aspect && ImageSizes.TryParseAspectRatio(aspect, out _)
            ? string.Create(CultureInfo.InvariantCulture, $"{ImageSizes.ForAspectRatio(aspect).Width}x{ImageSizes.ForAspectRatio(aspect).Height}")
        : null;

    private static ByteArrayContent File(DataContent image)
    {
        var file = new ByteArrayContent(image.Data.ToArray());
        file.Headers.ContentType = MediaTypeHeaderValue.Parse(MediaType(image));
        return file;
    }

    private static string MediaType(DataContent image) =>
        ImageSizes.SniffMediaType(image.Data.Span) ?? (image.MediaType is { Length: > 0 } given ? given.Split(';')[0].Trim() : "image/png");

    private static string Extension(DataContent image) => MediaType(image) switch
    {
        "image/jpeg" => "jpg",
        "image/webp" => "webp",
        "image/gif" => "gif",
        _ => "png",
    };

    /// <summary>Response → images and usage (no network access, so it can be tested on recordings).</summary>
    internal static ImageGenerationResponse Parse(string payload, string provider, string model)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payload);
        }
        catch (JsonException ex)
        {
            throw ProviderHttp.InvalidJson("the image response", payload.Length, ex, provider, model);
        }

        using var _ = document;
        var root = document.RootElement;
        var usage = root.TryGetProperty("usage", out var reported) && reported.ValueKind == JsonValueKind.Object ? Usage(reported) : null;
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
        var fallbackType = ImageSizes.MediaTypeFor(ImageSizes.NormalizeFormat(ResponsesParser.String(root, "output_format")) ?? "png");
        var contents = new List<AIContent>();
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in data.EnumerateArray())
            {
                if (ResponsesParser.String(item, "b64_json") is not { Length: > 0 } encoded)
                {
                    continue;
                }

                byte[] bytes;
                try
                {
                    bytes = Convert.FromBase64String(encoded);
                }
                catch (FormatException ex)
                {
                    throw new LlmException(LlmErrorKind.ServerError, $"{provider} ({model}): corrupted image in the response.", provider, model, innerException: ex);
                }

                contents.Add(new DataContent(bytes, ImageSizes.SniffMediaType(bytes) ?? fallbackType));
                if (ResponsesParser.String(item, "revised_prompt") is { Length: > 0 } revised)
                {
                    contents.Add(new TextContent(revised));
                }
            }
        }

        if (!contents.OfType<DataContent>().Any())
        {
            throw new LlmException(LlmErrorKind.ServerError, $"{provider} ({model}): the response contains no image.", provider, model);
        }

        return contents;
    }

    /// <summary>
    /// gpt-image usage: <c>input_tokens</c> (text and source images, including <c>cached_tokens</c>) and <c>output_tokens</c> with the
    /// <c>output_tokens_details</c> breakdown (image and text). Without the output breakdown, all output counts as image tokens
    /// (this is how the gpt-image-1 price list works).
    /// </summary>
    internal static UsageDetails Usage(JsonElement usage)
    {
        var input = ResponsesParser.Long(usage, "input_tokens") ?? 0;
        var output = ResponsesParser.Long(usage, "output_tokens") ?? 0;
        var inputDetails = usage.TryGetProperty("input_tokens_details", out var i) && i.ValueKind == JsonValueKind.Object ? i : default;
        var outputDetails = usage.TryGetProperty("output_tokens_details", out var o) && o.ValueKind == JsonValueKind.Object ? o : default;
        var imageIn = inputDetails.ValueKind == JsonValueKind.Object ? ResponsesParser.Long(inputDetails, "image_tokens") ?? 0 : 0;
        var textIn = inputDetails.ValueKind == JsonValueKind.Object ? ResponsesParser.Long(inputDetails, "text_tokens") : null;
        var cached = inputDetails.ValueKind == JsonValueKind.Object ? ResponsesParser.Long(inputDetails, "cached_tokens") : null;
        var imageOut = outputDetails.ValueKind == JsonValueKind.Object ? ResponsesParser.Long(outputDetails, "image_tokens") ?? output : output;
        return new UsageDetails
        {
            InputTokenCount = input,
            InputTextTokenCount = textIn ?? input - imageIn,
            CachedInputTokenCount = cached,
            OutputTokenCount = output,
            TotalTokenCount = ResponsesParser.Long(usage, "total_tokens") ?? input + output,
            AdditionalCounts = new()
            {
                [ZiarnoKeys.ImageInputTokens] = imageIn,
                [ZiarnoKeys.ImageOutputTokens] = imageOut,
            },
        };
    }

    /// <summary>
    /// Free check: <c>POST /images/generations</c> with <c>n: 0</c>. The provider validates the key, then the model (Azure: the
    /// deployment) and only then the number of images, so a refusal saying that <c>n</c> is below the minimum (400, <c>param: n</c>)
    /// means that the key and the image model work and nothing was generated. Measured in November 2026: OpenAI: gpt-image-1-mini → 400
    /// <c>n</c>, a chat model (gpt-6-luna) or a nonexistent model → 400 <c>param: model</c>, a wrong key → 401; Azure: a gpt-image-1.5
    /// deployment → 400 <c>n</c>, a missing deployment → 404 <c>DeploymentNotFound</c>, a wrong key → 401. <c>GET /models/{model}</c>
    /// was rejected: in Azure v1 it sees base models rather than deployments (404 for an existing gpt-image-1.5 deployment), and in
    /// OpenAI it accepts models that do not generate images. The check does not prove anything about billing (spending limits).
    /// </summary>
    public async Task ProbeAsync(string modelId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        var body = new JsonObject { ["model"] = modelId, ["prompt"] = "Check.", ["n"] = 0 }.ToJsonString();
        using var http = await settings.CreateRequestAsync("images/generations", body, stream: false, cancellationToken).ConfigureAwait(false);
        var client = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        client.Timeout = Timeout.InfiniteTimeSpan;
        using var response = await ProviderHttp.SendAsync(client, http, settings.RequestTimeout, settings.ProviderName, modelId, cancellationToken)
            .ConfigureAwait(false);
        var payload = await ProviderHttp.ReadStringAsync(response, settings.RequestTimeout, settings.ProviderName, modelId, cancellationToken)
            .ConfigureAwait(false);
        if (!IsProbeAccepted((int)response.StatusCode, payload))
        {
            throw OpenAIErrors.FromHttp((int)response.StatusCode, response.Headers, payload, settings.ProviderName, modelId);
        }
    }

    /// <summary>Whether the response to the <c>n: 0</c> check proves the key and the model (no network access, so it can be tested).</summary>
    internal static bool IsProbeAccepted(int status, string payload)
    {
        if (status is >= 200 and < 300)
        {
            return true;   // accepting n = 0 (rejected today) also proves the key and the model
        }

        if (status != 400)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                && ResponsesParser.String(error, "param") == "n";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}
