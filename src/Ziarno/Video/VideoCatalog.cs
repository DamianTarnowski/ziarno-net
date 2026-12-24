using System.Diagnostics.CodeAnalysis;
using Ziarno.Pipeline;
using Ziarno.Providers;

namespace Ziarno;

/// <summary>Model of a video task after merging the configuration.</summary>
[Experimental(ZiarnoDiagnostics.Video)]
public sealed record VideoModelRoute(
    string ModelAlias,
    string Provider,
    string ProviderType,
    string ModelId,
    ModelPricing? Pricing,
    bool Local);

/// <summary>Route of a video task: candidates in order and the task settings.</summary>
[Experimental(ZiarnoDiagnostics.Video)]
public sealed record VideoTaskRoute(string Task, IReadOnlyList<VideoModelRoute> Candidates, VideoTaskOptions Settings)
{
    public VideoModelRoute Primary => Candidates[0];
}

/// <summary>Validation of the video task configuration at startup (fail closed).</summary>
[Experimental(ZiarnoDiagnostics.Video)]
internal static class VideoCatalog
{
    public static readonly string[] Resolutions = ["360p", "480p", "720p", "1080p", "4K"];
    public static readonly string[] PersonGenerationModes = ["disallow", "dont_allow", "allow_adult", "allow_all"];
    public const int MaxDurationSeconds = 60;
    public const int MaxCount = 4;
    public const string DefaultResolution = "720p";
    public const int DefaultTimeoutSeconds = 600;

    /// <summary>
    /// Whether the price list has a rate for the resolution and audio: a per-second rate (an explicit 0 counts) or, for models billed by
    /// video tokens (<see cref="VideoCapabilities.BilledByTokens"/>), a price of output tokens. Without a rate the cost would silently be 0.
    /// </summary>
    public static bool HasVideoRate(ModelPricing pricing, VideoCapabilities caps, string resolution, bool withAudio) =>
        pricing.VideoRatePerSecond(resolution, withAudio) is not null
        || (caps.BilledByTokens && (pricing.VideoOutputPerMillion is not null || pricing.OutputPerMillion > 0));

    public static string? NormalizeResolution(string? resolution)
    {
        if (string.IsNullOrWhiteSpace(resolution))
        {
            return null;
        }

        var trimmed = resolution.Trim();
        return trimmed.Equals("4k", StringComparison.OrdinalIgnoreCase) ? "4K"
            : Resolutions.FirstOrDefault(r => r.Equals(trimmed, StringComparison.OrdinalIgnoreCase)) ?? trimmed;
    }

    public static List<string> Validate(ZiarnoOptions options, Func<string, string?, VideoCapabilities?> capabilities)
    {
        var errors = new List<string>();
        if (options.Video.PollIntervalSeconds is <= 0 or > TimerLimits.MaxSeconds)
        {
            errors.Add($"Video:PollIntervalSeconds must be positive and at most {TimerLimits.MaxSeconds}.");
        }

        if (options.Video.ReservationTtlSeconds <= 0)
        {
            errors.Add("Video:ReservationTtlSeconds must be positive.");
        }

        if (options.Video.ResultCacheMegabytes < 0)
        {
            errors.Add("Video:ResultCacheMegabytes must not be negative (0 disables the clip cache).");
        }

        if (options.Video.ResultCacheMinutes < 0)
        {
            errors.Add("Video:ResultCacheMinutes must not be negative (0 disables the clip cache).");
        }

        foreach (var (name, task) in options.Video.Tasks)
        {
            var path = $"Video:Tasks:{name}";
            var models = Models(options, path, task.Model, task.Fallback, errors);
            var resolution = NormalizeResolution(task.Resolution);
            if (resolution is not null && !Resolutions.Contains(resolution, StringComparer.Ordinal))
            {
                errors.Add($"{path}:Resolution '{task.Resolution}' is not allowed; use one of: {string.Join(", ", Resolutions)}.");
                resolution = null;
            }

            string? aspect = null;
            if (!string.IsNullOrWhiteSpace(task.AspectRatio))
            {
                aspect = task.AspectRatio.Trim();
                if (!ImageSizes.TryParseAspectRatio(aspect, out _))
                {
                    errors.Add($"{path}:AspectRatio '{task.AspectRatio}': expected 'width:height' (such as 16:9).");
                    aspect = null;
                }
            }

            if (task.DurationSeconds is < 1 or > MaxDurationSeconds)
            {
                errors.Add($"{path}:DurationSeconds must be in the range 1–{MaxDurationSeconds}.");
            }

            if (!string.IsNullOrWhiteSpace(task.PersonGeneration)
                && !PersonGenerationModes.Contains(task.PersonGeneration.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                errors.Add($"{path}:PersonGeneration '{task.PersonGeneration}' is not allowed; use one of: {string.Join(", ", PersonGenerationModes)}.");
            }

            if (task.Count is < 1 or > MaxCount)
            {
                errors.Add($"{path}:Count must be in the range 1–{MaxCount}.");
            }

            if (task.TimeoutSeconds is <= 0 or > TimerLimits.MaxSeconds)
            {
                errors.Add($"{path}:TimeoutSeconds must be positive and at most {TimerLimits.MaxSeconds}.");
            }
            else if (options.Video.ReservationTtlSeconds > 0 && (task.TimeoutSeconds ?? DefaultTimeoutSeconds) > options.Video.ReservationTtlSeconds)
            {
                // The reservation must last at least as long as GenerateVideoAsync waits for a clip; otherwise the tenant limit would stop counting it
                // before the operation settles.
                errors.Add($"{path}:TimeoutSeconds ({task.TimeoutSeconds ?? DefaultTimeoutSeconds} s) is longer than Video:ReservationTtlSeconds " +
                    $"({options.Video.ReservationTtlSeconds} s); the budget reservation would expire during generation.");
            }

            if (task.CheckTimeoutSeconds is <= 0)
            {
                errors.Add($"{path}:CheckTimeoutSeconds must be positive.");
            }

            var supportedModels = new List<(string Alias, VideoCapabilities Caps)>();
            var effectiveResolution = resolution ?? DefaultResolution;
            foreach (var (alias, model) in models)
            {
                var caps = capabilities(model.Provider, model.Model);
                if (caps is null)
                {
                    errors.Add($"{path}: model '{alias}' ('{model.Model}'): provider '{model.Provider}' does not support video generation with this model.");
                    continue;
                }

                supportedModels.Add((alias, caps));

                // A rate for the task's resolution is required for every model that supports it; without one the cost would silently be 0. A model
                // without a price list stays without cost and budget, as in other tasks; a price of 0 must be given explicitly.
                var withAudio = (task.Audio ?? true) && caps.Audio;
                if (ZiarnoCatalog.ResolvePricing(options, model, ZiarnoCatalog.MapRetired(options, model.Model, [])) is { } pricing
                    && caps.Resolutions.Contains(effectiveResolution, StringComparer.OrdinalIgnoreCase)
                    && !HasVideoRate(pricing, caps, effectiveResolution, withAudio))
                {
                    errors.Add($"{path}: the price list of model '{alias}' has no rate for resolution '{effectiveResolution}'" +
                        $"{(withAudio ? " with audio" : "")} (Models:{alias}:Pricing — VideoPerSecondByResolution / VideoPerSecond" +
                        $"{(caps.BilledByTokens ? " or VideoOutputPerMillion" : "")}; give a price of 0 explicitly).");
                }
            }

            if (supportedModels.Count > 0)
            {
                var before = errors.Count;
                if (resolution is not null && !supportedModels.Any(m => m.Caps.Resolutions.Contains(resolution, StringComparer.OrdinalIgnoreCase)))
                {
                    errors.Add($"{path}: no model of the task supports resolution '{resolution}'.");
                }

                if (aspect is not null && !supportedModels.Any(m => m.Caps.AspectRatios.Contains(aspect, StringComparer.OrdinalIgnoreCase)))
                {
                    errors.Add($"{path}: no model of the task supports aspect ratio '{aspect}'.");
                }

                if (task.DurationSeconds is { } duration
                    && duration is >= 1 and <= MaxDurationSeconds
                    && !supportedModels.Any(m => m.Caps.AcceptsDuration(duration)))
                {
                    errors.Add($"{path}: no model of the task supports a duration of {duration} s.");
                }

                if (task.Count is { } count && count is >= 1 and <= MaxCount
                    && !supportedModels.Any(m => count <= Math.Max(m.Caps.MaxVideosPerRequest, 1)))
                {
                    errors.Add($"{path}: no model of the task produces {count} clips in one request.");
                }

                // Each setting alone has a model that accepts it, but no model accepts the whole order; without this check it would fail only at run time.
                if (errors.Count == before && !supportedModels.Any(m =>
                    (resolution is null || m.Caps.Resolutions.Contains(resolution, StringComparer.OrdinalIgnoreCase))
                    && (aspect is null || m.Caps.AspectRatios.Contains(aspect, StringComparer.OrdinalIgnoreCase))
                    && (task.DurationSeconds is not { } seconds || m.Caps.AcceptsDuration(seconds))
                    && (task.Count is not { } clips || clips <= Math.Max(m.Caps.MaxVideosPerRequest, 1))))
                {
                    errors.Add($"{path}: no model of the task accepts the given resolution, aspect ratio, duration and number of clips together.");
                }
            }
        }

        return errors;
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
                result.Add((alias, model));
            }
        }

        return result;
    }

    public static VideoTaskRoute Build(ZiarnoOptions options, string task, List<string> warnings)
    {
        if (!options.Video.Tasks.TryGetValue(task, out var settings))
        {
            var list = options.Video.Tasks.Keys.Order(StringComparer.Ordinal).ToList();
            throw new InvalidOperationException(
                $"Ziarno: there is no video task '{task}' (Ziarno:Video:Tasks). Available: {(list.Count == 0 ? "(none)" : string.Join(", ", list))}.");
        }

        return new VideoTaskRoute(task, [.. new[] { settings.Model }.Concat(settings.Fallback).Select(alias =>
        {
            var model = options.Models[alias];
            var effectiveModel = ZiarnoCatalog.MapRetired(options, model.Model, warnings);
            return new VideoModelRoute(
                alias,
                model.Provider,
                options.Providers[model.Provider].Type,
                effectiveModel,
                ZiarnoCatalog.ResolvePricing(options, model, effectiveModel),
                model.Local);
        })], settings);
    }
}
