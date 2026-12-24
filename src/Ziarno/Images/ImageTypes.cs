using System.Buffers.Binary;
using System.Drawing;
using System.Globalization;
using Microsoft.Extensions.AI;

namespace Ziarno;

/// <summary>
/// Ziarno image options: a subclass of <see cref="ImageGenerationOptions"/>, so it works with the regular <c>GenerateAsync</c> and the
/// MEAI shortcuts (<c>GenerateImagesAsync</c>, <c>EditImageAsync</c>). Empty fields take their value from the task. The provider
/// receives the same class already merged with the task (size in <see cref="ImageGenerationOptions.ImageSize"/>, aspect ratio in
/// <see cref="AspectRatio"/>).
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental("MEAI001")]
public sealed class ZiarnoImageGenerationOptions : ImageGenerationOptions
{
    /// <summary>Aspect ratio (<c>3:2</c>, <c>1:1</c>…), used when code does not set <see cref="ImageGenerationOptions.ImageSize"/>.</summary>
    public string? AspectRatio { get; set; }

    /// <summary>Quality (<c>low</c>, <c>medium</c>, <c>high</c>, <c>auto</c>…).</summary>
    public string? Quality { get; set; }

    /// <summary>Gemini resolution (<c>1K</c>, <c>2K</c>, <c>4K</c>).</summary>
    public string? Resolution { get; set; }

    /// <summary>Background (<c>auto</c>, <c>opaque</c>, <c>transparent</c>).</summary>
    public string? Background { get; set; }

    /// <summary>Compression 0–100 (jpeg, webp).</summary>
    public int? Compression { get; set; }

    /// <summary>The provider's content filter (<c>auto</c>, <c>low</c>).</summary>
    public string? Moderation { get; set; }

    /// <summary>Fidelity to the source images when editing (<c>high</c>, <c>low</c>; OpenAI gpt-image-1.5 and 1-mini).</summary>
    public string? InputFidelity { get; set; }

    /// <summary>
    /// Edit mask (a PNG with an alpha channel, the same size as the first source image; the model changes the transparent areas). Only
    /// providers with mask support (OpenAI) accept it; the task's other models are skipped when it is set.
    /// </summary>
    public DataContent? Mask { get; set; }

    /// <summary>Instructions placed after the task instructions and before the description.</summary>
    public string? Instructions { get; set; }

    /// <summary>The same as <see cref="Copy"/>, so that <c>ConfigureOptions</c> of Microsoft.Extensions.AI keeps the fields of this class.</summary>
    public override ImageGenerationOptions Clone() => Copy();

    /// <summary>Copies the options (without sharing dictionaries).</summary>
    public ZiarnoImageGenerationOptions Copy() => new()
    {
        Count = Count,
        ImageSize = ImageSize,
        MediaType = MediaType,
        ModelId = ModelId,
        ResponseFormat = ResponseFormat,
        StreamingCount = StreamingCount,
        RawRepresentationFactory = RawRepresentationFactory,
        AdditionalProperties = AdditionalProperties?.Clone(),
        AspectRatio = AspectRatio,
        Quality = Quality,
        Resolution = Resolution,
        Background = Background,
        Compression = Compression,
        Moderation = Moderation,
        InputFidelity = InputFidelity,
        Mask = Mask,
        Instructions = Instructions,
    };
}

/// <summary>
/// What Ziarno adds to an image response. <see cref="ImageGenerationResponse"/> in MEAI has no <c>AdditionalProperties</c>, so
/// this goes to <see cref="ImageGenerationResponse.RawRepresentation"/> (read it with
/// <see cref="ZiarnoImageExtensions.GetModelAlias"/>, <see cref="ZiarnoImageExtensions.GetCost"/>). Each image also carries the model
/// alias and the provider in its <c>AdditionalProperties</c>.
/// </summary>
/// <param name="Model">Configured alias of the model that generated the images (the fallback model after a failover).</param>
/// <param name="Provider">Provider.</param>
/// <param name="ProviderModelId">Model ID at the provider.</param>
/// <param name="Cost">Cost according to the configured pricing (null: the model has no pricing).</param>
/// <param name="Currency">Currency of the cost.</param>
/// <param name="Edit">Whether source images were edited.</param>
/// <param name="RevisedPrompt">The description as rewritten by the provider, when the provider returns it.</param>
public sealed record ZiarnoImageResult(
    string Model, string Provider, string ProviderModelId, decimal? Cost, string? Currency, bool Edit, string? RevisedPrompt = null)
{
    /// <summary>
    /// Actual sizes of the returned images in pixels, in image order, read from the PNG/JPEG/WebP/GIF headers; an empty size (0×0) means an
    /// unknown format. Gemini Image picks the pixel size itself (e.g. 1264×848 for 3:2 at 1K), so it may differ from the requested
    /// <see cref="ImageGenerationOptions.ImageSize"/>.
    /// </summary>
    public IReadOnlyList<Size> Dimensions { get; init; } = [];

    /// <summary>The exact size requested (by code or by the task); null: an aspect ratio or nothing was requested.</summary>
    public Size? RequestedSize { get; init; }
}

/// <summary>Image sizes and aspect ratios: parses configuration text and matches it to what the provider supports.</summary>
public static class ImageSizes
{
    /// <summary>Standard gpt-image-* sizes (square, landscape 3:2, portrait 2:3).</summary>
    public static readonly IReadOnlyList<Size> OpenAIStandard = [new(1024, 1024), new(1536, 1024), new(1024, 1536)];

    /// <summary>Aspect ratios accepted by the Gemini Image models (<c>imageConfig.aspectRatio</c>).</summary>
    public static readonly IReadOnlyList<string> GeminiAspectRatios = ["1:1", "2:3", "3:2", "3:4", "4:3", "4:5", "5:4", "9:16", "16:9", "21:9"];

    /// <summary>
    /// Closest standard OpenAI size for an aspect ratio: wider than 1.1 gives 1536x1024 (an exact 3:2 poster), narrower than 0.9 gives
    /// 1024x1536, anything else gives the square.
    /// </summary>
    public static Size ForAspectRatio(string aspectRatio)
    {
        if (!TryParseAspectRatio(aspectRatio, out var ratio))
        {
            throw new ArgumentException($"Ziarno: aspect ratio '{aspectRatio}': expected 'width:height', e.g. 3:2.", nameof(aspectRatio));
        }

        return ratio > 1.1 ? OpenAIStandard[1] : ratio < 0.9 ? OpenAIStandard[2] : OpenAIStandard[0];
    }

    /// <summary>Closest aspect ratio from the Gemini list for a size or another aspect ratio.</summary>
    public static string NearestGeminiAspectRatio(double ratio) =>
        ratio > 0 && double.IsFinite(ratio)
            ? GeminiAspectRatios.MinBy(a => Math.Abs(Math.Log(Ratio(a) / ratio)))!
            : throw new ArgumentOutOfRangeException(nameof(ratio), ratio, "Ziarno: the aspect ratio must be a positive finite number.");

    /// <summary><c>1536x1024</c> → the size; <c>auto</c> and empty text → false.</summary>
    public static bool TryParseSize(string? text, out Size size)
    {
        size = default;
        var parts = (text ?? "").Trim().ToLowerInvariant().Split('x', 2);
        if (parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var width)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var height)
            && width is > 0 and <= 16_384 && height is > 0 and <= 16_384)
        {
            size = new Size(width, height);
            return true;
        }

        return false;
    }

    /// <summary><c>3:2</c> → 1.5.</summary>
    public static bool TryParseAspectRatio(string? text, out double ratio)
    {
        ratio = 0;
        var parts = (text ?? "").Trim().Split(':', 2);
        if (parts.Length == 2
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var w)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var h)
            && w > 0 && h > 0 && w / h is > 0 and < double.PositiveInfinity and var quotient)
        {
            ratio = quotient;
            return true;
        }

        return false;
    }

    private static double Ratio(string aspect) => TryParseAspectRatio(aspect, out var ratio) ? ratio : 1;

    /// <summary>
    /// Image width and height in pixels read from the file header, without an imaging library: PNG (IHDR), JPEG (first SOF marker), WebP
    /// (VP8, VP8L, VP8X) and GIF (logical screen). False: another format or a truncated header.
    /// </summary>
    public static bool TryReadDimensions(ReadOnlySpan<byte> data, out Size size)
    {
        size = default;
        switch (SniffMediaType(data))
        {
            case "image/png" when data.Length >= 24 && data[12] == 'I' && data[13] == 'H' && data[14] == 'D' && data[15] == 'R':
                return Positive(BinaryPrimitives.ReadInt32BigEndian(data[16..]), BinaryPrimitives.ReadInt32BigEndian(data[20..]), out size);
            case "image/jpeg":
                return TryReadJpeg(data, out size);
            case "image/webp" when data.Length >= 30:
                var chunk = data.Slice(12, 4);
                if (chunk.SequenceEqual("VP8X"u8))
                {
                    // Canvas: 24-bit little-endian (width − 1) and (height − 1), starting at byte 24.
                    return Positive((data[24] | (data[25] << 8) | (data[26] << 16)) + 1, (data[27] | (data[28] << 8) | (data[29] << 16)) + 1, out size);
                }

                if (chunk.SequenceEqual("VP8L"u8) && data[20] == 0x2F)
                {
                    // Lossless: after the 0x2F byte, 14 bits of (width − 1) and 14 bits of (height − 1).
                    var bits = BinaryPrimitives.ReadUInt32LittleEndian(data[21..]);
                    return Positive((int)(bits & 0x3FFF) + 1, (int)((bits >> 14) & 0x3FFF) + 1, out size);
                }

                if (chunk.SequenceEqual("VP8 "u8) && data[23] == 0x9D && data[24] == 0x01 && data[25] == 0x2A)
                {
                    // Lossy: after the frame start code 9D 01 2A, 14 bits each of width and height (the 2 top bits are the scale).
                    return Positive(BinaryPrimitives.ReadUInt16LittleEndian(data[26..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(data[28..]) & 0x3FFF, out size);
                }

                return false;
            case "image/gif" when data.Length >= 10:
                return Positive(BinaryPrimitives.ReadUInt16LittleEndian(data[6..]), BinaryPrimitives.ReadUInt16LittleEndian(data[8..]), out size);
            default:
                return false;
        }
    }

    /// <summary>Image size from a Ziarno response (stored at generation time) or from the file header; null: unknown format.</summary>
    public static Size? GetDimensions(DataContent image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.AdditionalProperties?.TryGetValue(ZiarnoKeys.ImageWidth, out var w) == true && w is int width
            && image.AdditionalProperties.TryGetValue(ZiarnoKeys.ImageHeight, out var h) && h is int height)
        {
            return new Size(width, height);
        }

        return TryReadDimensions(image.Data.Span, out var size) ? size : null;
    }

    private static bool TryReadJpeg(ReadOnlySpan<byte> data, out Size size)
    {
        size = default;
        var i = 2;
        while (i + 4 <= data.Length)
        {
            if (data[i] != 0xFF)
            {
                return false;
            }

            var marker = data[i + 1];
            if (marker == 0xFF)
            {
                i++;               // padding between markers
                continue;
            }

            if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7))
            {
                i += 2;            // markers without a length
                continue;
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(data[(i + 2)..]);
            if (length < 2)
            {
                return false;
            }

            // SOF0–SOF15 without DHT (C4), JPG (C8) and DAC (CC): after the length come precision (1 B), height and width (2 B each).
            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                return i + 9 <= data.Length
                    && Positive(BinaryPrimitives.ReadUInt16BigEndian(data[(i + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(data[(i + 5)..]), out size);
            }

            if (marker is 0xD9 or 0xDA)
            {
                return false;      // end of image, or image data before SOF
            }

            i += 2 + length;
        }

        return false;
    }

    private static bool Positive(int width, int height, out Size size)
    {
        size = width > 0 && height > 0 ? new Size(width, height) : default;
        return width > 0 && height > 0;
    }

    /// <summary>Media type of an image file from its header (PNG, JPEG, WebP, GIF), or null.</summary>
    public static string? SniffMediaType(ReadOnlySpan<byte> data) =>
        data.Length >= 8 && data[0] == 0x89 && data[1] == 'P' && data[2] == 'N' && data[3] == 'G' ? "image/png"
        : data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF ? "image/jpeg"
        : data.Length >= 12 && data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F' && data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P' ? "image/webp"
        : data.Length >= 4 && data[0] == 'G' && data[1] == 'I' && data[2] == 'F' && data[3] == '8' ? "image/gif"
        : null;

    /// <summary>Media type for a Ziarno format name (<c>png</c>, <c>jpeg</c>, <c>webp</c>).</summary>
    public static string MediaTypeFor(string format) => format switch
    {
        "jpeg" => "image/jpeg",
        "webp" => "image/webp",
        _ => "image/png",
    };

    /// <summary>Format from configuration or code (<c>png</c>, <c>image/jpeg</c>, <c>jpg</c>…) → the Ziarno name; null: not set; an unknown format is returned unchanged.</summary>
    public static string? NormalizeFormat(string? format) => format?.Split(';')[0].Trim().ToLowerInvariant() switch
    {
        null or "" => null,
        "png" or "image/png" => "png",
        "jpeg" or "jpg" or "image/jpeg" or "image/jpg" => "jpeg",
        "webp" or "image/webp" => "webp",
        var other => other,
    };
}

/// <summary>Shortcuts for images.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("MEAI001")]
public static class ZiarnoImageExtensions
{
    /// <summary>Configured alias of the model that generated the images (the fallback model after a failover).</summary>
    public static string? GetModelAlias(this ImageGenerationResponse response) =>
        (response ?? throw new ArgumentNullException(nameof(response))).RawRepresentation is ZiarnoImageResult result ? result.Model : null;

    /// <summary>Cost of the call according to the configured pricing (null: the model has no pricing).</summary>
    public static decimal? GetCost(this ImageGenerationResponse response) =>
        (response ?? throw new ArgumentNullException(nameof(response))).RawRepresentation is ZiarnoImageResult result ? result.Cost : null;

    /// <summary>Actual image sizes in pixels (from the file headers), in the order of <see cref="GetImages"/>.</summary>
    public static IReadOnlyList<Size> GetDimensions(this ImageGenerationResponse response) =>
        (response ?? throw new ArgumentNullException(nameof(response))).RawRepresentation is ZiarnoImageResult { Dimensions.Count: > 0 } result
            ? result.Dimensions
            : [.. response.Contents.OfType<DataContent>().Select(d => ImageSizes.GetDimensions(d) ?? Size.Empty)];

    /// <summary>Images in the response (<see cref="DataContent"/>): at least one, otherwise an exception is thrown.</summary>
    public static IReadOnlyList<DataContent> GetImages(this ImageGenerationResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var images = response.Contents.OfType<DataContent>().ToList();
        return images.Count > 0 ? images : throw new InvalidOperationException("Ziarno: the response contains no image.");
    }
}
