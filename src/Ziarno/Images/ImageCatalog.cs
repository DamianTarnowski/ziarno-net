using Ziarno.Providers;

namespace Ziarno;

/// <summary>Model of an image task after merging the configuration.</summary>
/// <param name="ModelAlias">Alias from <c>Ziarno:Models</c>.</param>
/// <param name="Provider">Provider name.</param>
/// <param name="ProviderType">Provider type.</param>
/// <param name="ModelId">Identifier at the provider (Azure: deployment name).</param>
/// <param name="Pricing">Pricing (text and image tokens, fixed price per image).</param>
/// <param name="Local">The model runs on your own hardware.</param>
public sealed record ImageModelRoute(string ModelAlias, string Provider, string ProviderType, string ModelId, ModelPricing? Pricing, bool Local);

/// <summary>Route of an image task: models in order and image settings.</summary>
public sealed record ImageTaskRoute(string Task, IReadOnlyList<ImageModelRoute> Candidates, ImageTaskOptions Settings)
{
    public ImageModelRoute Primary => Candidates[0];
}

/// <summary>Image tasks from configuration: validation at startup (fail-closed) and routes.</summary>
internal static class ImageCatalog
{
    public static readonly string[] Formats = ["png", "jpeg", "webp"];
    public static readonly string[] Qualities = ["low", "medium", "high", "xhigh", "max", "auto"];
    public static readonly string[] Resolutions = ["512", "1K", "2K", "4K"];
    public static readonly string[] Backgrounds = ["auto", "opaque", "transparent"];
    public static readonly string[] ModerationLevels = ["auto", "low"];
    public static readonly string[] Fidelities = ["high", "low"];

    /// <summary>Maximum number of images in one task call (OpenAI <c>n</c> up to 10).</summary>
    public const int MaxCount = 10;

    /// <summary>Configuration errors of image tasks.</summary>
    /// <param name="options">Configuration.</param>
    /// <param name="capabilities">Capabilities of the provider with this name (null means no image support).</param>
    public static List<string> Validate(ZiarnoOptions options, Func<string, ImageCapabilities?> capabilities)
    {
        var errors = new List<string>();
        foreach (var (name, task) in options.Images.Tasks)
        {
            var path = $"Images:Tasks:{name}";
            var models = Models(options, path, task.Model, task.Fallback, errors);
            var format = ImageSizes.NormalizeFormat(task.OutputFormat);
            if (format is not null && !Formats.Contains(format))
            {
                errors.Add($"{path}:OutputFormat '{task.OutputFormat}' is not allowed; use one of: {string.Join(", ", Formats)}.");
                format = null;
            }

            Check(errors, path, "Quality", task.Quality, Qualities);
            Check(errors, path, "Resolution", task.Resolution, Resolutions);
            Check(errors, path, "Background", task.Background, Backgrounds);
            Check(errors, path, "Moderation", task.Moderation, ModerationLevels);
            Check(errors, path, "InputFidelity", task.InputFidelity, Fidelities);
            if (!string.IsNullOrWhiteSpace(task.Size) && !task.Size.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase)
                && !ImageSizes.TryParseSize(task.Size, out _))
            {
                errors.Add($"{path}:Size '{task.Size}': expected 'WIDTHxHEIGHT' (for example 1536x1024) or 'auto'.");
            }

            if (!string.IsNullOrWhiteSpace(task.AspectRatio) && !ImageSizes.TryParseAspectRatio(task.AspectRatio, out _))
            {
                errors.Add($"{path}:AspectRatio '{task.AspectRatio}': expected 'width:height' (for example 3:2).");
            }

            if (task.Count is < 1 or > MaxCount)
            {
                errors.Add($"{path}:Count must be in the range 1–{MaxCount}.");
            }

            if (task.Compression is < 0 or > 100)
            {
                errors.Add($"{path}:Compression must be in the range 0–100.");
            }

            if (task.TimeoutSeconds is <= 0)
            {
                errors.Add($"{path}:TimeoutSeconds must be positive (not set: the provider's timeout).");
            }

            if (task.CheckTimeoutSeconds is <= 0)
            {
                errors.Add($"{path}:CheckTimeoutSeconds must be positive (not set: computed).");
            }

            var transparent = string.Equals(task.Background?.Trim(), "transparent", StringComparison.OrdinalIgnoreCase);
            if (transparent && format == "jpeg")
            {
                errors.Add($"{path}: a transparent background requires the png or webp format (OutputFormat: {task.OutputFormat}).");
            }

            foreach (var (alias, model) in models)
            {
                var caps = capabilities(model.Provider);
                if (caps is null)
                {
                    errors.Add($"{path}: model '{alias}': provider '{model.Provider}' does not support images.");
                    continue;
                }

                if (format is not null && !caps.Formats.Contains(format, StringComparer.OrdinalIgnoreCase))
                {
                    errors.Add($"{path}: model '{alias}' does not produce the '{format}' format (available: {string.Join(", ", caps.Formats)}).");
                }

                if (transparent && !caps.TransparentBackground)
                {
                    // Fail-closed: after failover, an image with a white background instead of a transparent one is an application bug, not a cosmetic issue.
                    errors.Add($"{path}: model '{alias}' (provider '{model.Provider}') does not support a transparent background.");
                }
            }
        }

        return errors;
    }

    private static void Check(List<string> errors, string path, string field, string? value, string[] allowed)
    {
        if (!string.IsNullOrWhiteSpace(value) && !allowed.Contains(value.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            errors.Add($"{path}:{field} '{value}' is not allowed; use one of: {string.Join(", ", allowed)}.");
        }
    }

    private static List<(string Alias, ModelOptions Model)> Models(
        ZiarnoOptions options, string path, string primary, List<string> fallback, List<string> errors)
    {
        var result = new List<(string, ModelOptions)>();
        if (string.IsNullOrWhiteSpace(primary))
        {
            errors.Add($"{path}: Model is missing (an alias from Models).");
            return result;
        }

        foreach (var alias in new[] { primary }.Concat(fallback))
        {
            if (string.IsNullOrWhiteSpace(alias) || !options.Models.TryGetValue(alias, out var model))
            {
                errors.Add($"{path}: model '{alias}' does not exist in Models.");
            }
            else if (options.Providers.ContainsKey(model.Provider))
            {
                result.Add((alias, model));   // model validation reports a missing provider
            }
        }

        return result;
    }

    /// <summary>
    /// Startup warnings: a task with an exact <c>Size</c> on a model that does not honor it (Gemini Image picks the
    /// pixels from the aspect ratio and resolution). The application should read the actual size from the response
    /// (<see cref="ZiarnoImageExtensions.GetDimensions"/>) or request an aspect ratio.
    /// </summary>
    public static List<string> Warnings(ZiarnoOptions options, Func<string, ImageCapabilities?> capabilities)
    {
        var warnings = new List<string>();
        foreach (var (name, task) in options.Images.Tasks)
        {
            if (!ImageSizes.TryParseSize(task.Size, out var size))
            {
                continue;
            }

            foreach (var (alias, model) in Models(options, $"Images:Tasks:{name}", task.Model, task.Fallback, []))
            {
                if (capabilities(model.Provider) is { ExactSize: false })
                {
                    warnings.Add(
                        $"Images:Tasks:{name}:Size {size.Width}x{size.Height}: model '{alias}' does not honor a size in pixels (it receives the aspect ratio " +
                        $"{ImageSizes.NearestGeminiAspectRatio((double)size.Width / size.Height)} and picks the pixels itself); read the size from the response (GetDimensions).");
                }
            }
        }

        return warnings;
    }

    public static ImageTaskRoute Build(ZiarnoOptions options, string task, List<string> warnings)
    {
        if (!options.Images.Tasks.TryGetValue(task, out var settings))
        {
            var list = options.Images.Tasks.Keys.Order(StringComparer.Ordinal).ToList();
            throw new InvalidOperationException(
                $"Ziarno: image task '{task}' does not exist (Ziarno:Images:Tasks). Available: {(list.Count == 0 ? "(none)" : string.Join(", ", list))}.");
        }

        return new ImageTaskRoute(task, [.. new[] { settings.Model }.Concat(settings.Fallback).Select(alias =>
        {
            var model = options.Models[alias];
            var effectiveModel = ZiarnoCatalog.MapRetired(options, model.Model, warnings);
            return new ImageModelRoute(
                alias, model.Provider, options.Providers[model.Provider].Type, effectiveModel,
                ZiarnoCatalog.ResolvePricing(options, model, effectiveModel), model.Local);
        })], settings);
    }
}
