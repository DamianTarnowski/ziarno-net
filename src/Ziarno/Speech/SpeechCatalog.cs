using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno;

/// <summary>Model of a speech task after configuration is merged.</summary>
/// <param name="ModelAlias">Alias from <c>Ziarno:Models</c>.</param>
/// <param name="Provider">Provider name.</param>
/// <param name="ProviderType">Provider type.</param>
/// <param name="ModelId">Identifier at the provider (in Azure Speech a pricing label; <c>voice</c> selects the voice).</param>
/// <param name="Pricing">Pricing (text and audio tokens, characters or minutes).</param>
/// <param name="Reasoning">Model reasoning from configuration (transcription with a general model, e.g. Gemini).</param>
/// <param name="Local">Model on own hardware (e.g. a local Whisper server).</param>
public sealed record SpeechModelRoute(
    string ModelAlias, string Provider, string ProviderType, string ModelId, ModelPricing? Pricing, ReasoningEffort? Reasoning, bool Local);

/// <summary>Route of a synthesis task: models in order, the cast (character → voice per model) and recording settings.</summary>
public sealed record TextToSpeechTaskRoute(string Task, IReadOnlyList<SpeechModelRoute> Candidates, TextToSpeechTaskOptions Settings)
{
    public SpeechModelRoute Primary => Candidates[0];

    /// <summary>Recording format of the task (default <c>wav</c>).</summary>
    public string Format => SpeechCatalog.NormalizeFormat(Settings.Format) ?? "wav";

    /// <summary>Pause between concatenated lines (default 300 ms).</summary>
    public TimeSpan Pause => TimeSpan.FromMilliseconds(Settings.PauseMs ?? 300);

    /// <summary>
    /// Provider voice for a character (or an application voice) on the given model: the cast entry for the alias, then for the provider name,
    /// and without an entry the name unchanged (a provider voice given directly). An empty entry or
    /// <see cref="TextToSpeechTaskOptions.NoVoice"/> ("-") is an entry removed by a configuration overlay; it is treated as absent.
    /// </summary>
    public string? VoiceFor(string? voice, SpeechModelRoute model)
    {
        if (!SpeechCatalog.IsVoice(voice))
        {
            return null;   // also "-" from an overlay (the task's voice was removed): the provider uses its default voice instead of receiving "-"
        }

        var key = voice!.Trim();
        foreach (var (name, perModel) in Settings.Voices)
        {
            if (!string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var (target, providerVoice) in perModel)
            {
                if (string.Equals(target, model.ModelAlias, StringComparison.OrdinalIgnoreCase) && SpeechCatalog.IsVoice(providerVoice))
                {
                    return providerVoice;
                }
            }

            foreach (var (target, providerVoice) in perModel)
            {
                if (string.Equals(target, model.Provider, StringComparison.OrdinalIgnoreCase) && SpeechCatalog.IsVoice(providerVoice))
                {
                    return providerVoice;
                }
            }
        }

        return key;
    }

    /// <summary>
    /// The task's voice when code gives none, for the check in <c>ai.CheckAsync()</c>: <see cref="TextToSpeechTaskOptions.Voice"/>, or without
    /// it the first character of the cast (ordered by name) that has a voice for every model of the task. As in real synthesis, the character
    /// is turned into the voice of the checked model by <see cref="VoiceFor"/> (validation already requires a voice for every model; the
    /// condition here prevents a character name from being sent as a voice). Null — a task without a voice and without such a character (the
    /// provider's default voice).
    /// </summary>
    public string? DefaultVoice =>
        SpeechCatalog.IsVoice(Settings.Voice) ? Settings.Voice!.Trim()
        : Settings.Voices
            .Where(c => Candidates.All(m => c.Value.Any(p => SpeechCatalog.IsVoice(p.Value)
                && (string.Equals(p.Key, m.ModelAlias, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Key, m.Provider, StringComparison.OrdinalIgnoreCase)))))
            .Select(c => c.Key).Order(StringComparer.Ordinal).FirstOrDefault();
}

/// <summary>Route of a transcription task.</summary>
public sealed record SpeechToTextTaskRoute(string Task, IReadOnlyList<SpeechModelRoute> Candidates, SpeechToTextTaskOptions Settings)
{
    public SpeechModelRoute Primary => Candidates[0];
}

/// <summary>Speech tasks from configuration: validation at startup (fail-closed) and routes.</summary>
internal static class SpeechCatalog
{
    private static readonly string[] Formats = ["wav", "pcm", "mp3", "opus"];

    /// <summary>Format from configuration or code (<c>mp3</c>, <c>audio/mpeg</c>, <c>wav</c>…) → Ziarno's name; null — none; unknown — unchanged.</summary>
    public static string? NormalizeFormat(string? format) => format?.Split(';')[0].Trim().ToLowerInvariant() switch
    {
        null or "" => null,
        "wav" or "wave" or "audio/wav" or "audio/x-wav" or "audio/wave" => "wav",
        "pcm" or "raw" or "audio/pcm" or "audio/l16" => "pcm",
        "mp3" or "mpeg" or "audio/mpeg" or "audio/mp3" => "mp3",
        "opus" or "ogg" or "audio/ogg" or "audio/opus" => "opus",
        var other => other,
    };

    /// <summary>Configuration errors of speech tasks.</summary>
    /// <param name="options">Configuration.</param>
    /// <param name="ttsCapabilities">What the provider with this name can do (null — no synthesis).</param>
    /// <param name="supportsStt">Whether the provider with this name transcribes.</param>
    public static List<string> Validate(ZiarnoOptions options, Func<string, SpeechCapabilities?> ttsCapabilities, Func<string, bool> supportsStt)
    {
        var errors = new List<string>();
        foreach (var (name, task) in options.Speech.TextToSpeech)
        {
            var path = $"Speech:TextToSpeech:{name}";
            var models = Models(options, path, task.Model, task.Fallback, errors);
            var format = NormalizeFormat(task.Format);
            if (format is not null && !Formats.Contains(format))
            {
                errors.Add($"{path}:Format '{task.Format}' is not allowed; use one of: {string.Join(", ", Formats)}.");
                format = null;
            }

            foreach (var (alias, model) in models)
            {
                var capabilities = ttsCapabilities(model.Provider);
                if (capabilities is null)
                {
                    errors.Add($"{path}: model '{alias}' — provider '{model.Provider}' does not support speech synthesis.");
                }
                else if (format is not null && !capabilities.Formats.Contains(format, StringComparer.OrdinalIgnoreCase))
                {
                    errors.Add($"{path}: model '{alias}' does not produce format '{format}' (available: {string.Join(", ", capabilities.Formats)}).");
                }
            }

            // Cast: every character must have a voice for every model of the task, so that it does not speak with a random voice after a failover.
            // Entries removed by an overlay (empty or "-") and entries for models outside the route do not stop startup; CastWarnings reports them.
            foreach (var (voice, perModel) in task.Voices)
            {
                if (!perModel.Values.Any(IsVoice))
                {
                    continue;   // the whole character was removed by an overlay
                }

                foreach (var (alias, model) in models)
                {
                    var mapped = perModel.Where(p => IsVoice(p.Value)).FirstOrDefault(p =>
                        string.Equals(p.Key, alias, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Key, model.Provider, StringComparison.OrdinalIgnoreCase)).Value;
                    if (!IsVoice(mapped))
                    {
                        errors.Add(
                            $"{path}:Voices:{voice}: no voice for model '{alias}' (provider '{model.Provider}') — the same character must have " +
                            "a voice for every model of the task, including fallbacks.");
                    }
                }
            }

            if (task.Speed is <= 0)
            {
                errors.Add($"{path}:Speed must be positive (1 — normal tempo).");
            }

            if (task.PauseMs is < 0 or > 10_000)
            {
                errors.Add($"{path}:PauseMs must be in the range 0–10000.");
            }

            if (task.TimeoutSeconds is <= 0)
            {
                errors.Add($"{path}:TimeoutSeconds must be positive (omit it for the provider's timeout).");
            }

            if (task.CheckTimeoutSeconds is <= 0)
            {
                errors.Add($"{path}:CheckTimeoutSeconds must be positive (omit it to have it computed).");
            }
        }

        foreach (var (name, task) in options.Speech.SpeechToText)
        {
            var path = $"Speech:SpeechToText:{name}";
            foreach (var (alias, model) in Models(options, path, task.Model, task.Fallback, errors))
            {
                if (!supportsStt(model.Provider))
                {
                    errors.Add($"{path}: model '{alias}' — provider '{model.Provider}' does not support speech transcription.");
                }
            }

            if (task.TimeoutSeconds is <= 0)
            {
                errors.Add($"{path}:TimeoutSeconds must be positive (omit it for the provider's timeout).");
            }

            if (task.CheckTimeoutSeconds is <= 0)
            {
                errors.Add($"{path}:CheckTimeoutSeconds must be positive (omit it to have it computed).");
            }
        }

        return errors;
    }

    /// <summary>Whether a cast entry is a voice; an empty one and <see cref="TextToSpeechTaskOptions.NoVoice"/> ("-") mean a removed entry.</summary>
    public static bool IsVoice(string? voice) =>
        !string.IsNullOrWhiteSpace(voice) && !string.Equals(voice.Trim(), TextToSpeechTaskOptions.NoVoice, StringComparison.Ordinal);

    /// <summary>
    /// Cast warnings, logged at startup without stopping it: an entry for a model outside the task's route (e.g. after the model was replaced
    /// in tests or in an environment) is ignored, and so is a character with all entries removed.
    /// </summary>
    public static List<string> CastWarnings(ZiarnoOptions options)
    {
        var warnings = new List<string>();
        foreach (var (name, task) in options.Speech.TextToSpeech)
        {
            var path = $"Speech:TextToSpeech:{name}";
            var models = Models(options, path, task.Model, task.Fallback, []);
            foreach (var (voice, perModel) in task.Voices)
            {
                if (!perModel.Values.Any(IsVoice))
                {
                    warnings.Add($"{path}:Voices:{voice}: all entries are removed (empty or '-') — the character is left out of the cast.");
                    continue;
                }

                foreach (var target in perModel.Where(p => IsVoice(p.Value)).Select(p => p.Key).Where(t =>
                    !models.Any(m => string.Equals(m.Alias, t, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(m.Model.Provider, t, StringComparison.OrdinalIgnoreCase))))
                {
                    warnings.Add($"{path}:Voices:{voice}:{target}: '{target}' is neither a model of this task nor its provider — entry ignored.");
                }
            }
        }

        return warnings;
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
            if (!options.Models.TryGetValue(alias, out var model))
            {
                errors.Add($"{path}: model '{alias}' does not exist in Models.");
            }
            else if (options.Providers.ContainsKey(model.Provider))
            {
                result.Add((alias, model));   // a missing provider is reported by the model validation
            }
        }

        return result;
    }

    public static TextToSpeechTaskRoute BuildTextToSpeech(ZiarnoOptions options, string task, List<string> warnings)
    {
        if (!options.Speech.TextToSpeech.TryGetValue(task, out var settings))
        {
            throw Unknown(task, "speech synthesis", "Ziarno:Speech:TextToSpeech", options.Speech.TextToSpeech.Keys);
        }

        return new TextToSpeechTaskRoute(task, Candidates(options, settings.Model, settings.Fallback, warnings), settings);
    }

    public static SpeechToTextTaskRoute BuildSpeechToText(ZiarnoOptions options, string task, List<string> warnings)
    {
        if (!options.Speech.SpeechToText.TryGetValue(task, out var settings))
        {
            throw Unknown(task, "transcription", "Ziarno:Speech:SpeechToText", options.Speech.SpeechToText.Keys);
        }

        return new SpeechToTextTaskRoute(task, Candidates(options, settings.Model, settings.Fallback, warnings), settings);
    }

    private static List<SpeechModelRoute> Candidates(ZiarnoOptions options, string primary, List<string> fallback, List<string> warnings) =>
        [.. new[] { primary }.Concat(fallback).Select(alias =>
        {
            var model = options.Models[alias];
            var effectiveModel = ZiarnoCatalog.MapRetired(options, model.Model, warnings);
            ReasoningLevels.TryParse(model.Reasoning, out var reasoning);
            return new SpeechModelRoute(
                alias, model.Provider, options.Providers[model.Provider].Type, effectiveModel,
                ZiarnoCatalog.ResolvePricing(options, model, effectiveModel), reasoning, model.Local);
        })];

    private static InvalidOperationException Unknown(string task, string what, string section, IEnumerable<string> known)
    {
        var list = known.Order(StringComparer.Ordinal).ToList();
        return new InvalidOperationException(
            $"Ziarno: there is no {what} task '{task}' ({section}). Available: {(list.Count == 0 ? "(none)" : string.Join(", ", list))}.");
    }
}
