using System.Globalization;

namespace Ziarno;

/// <summary>
/// Model shutdown dates announced by the providers: the application start logs a warning when a configured model disappears within
/// 90 days or has already disappeared. Only dates stated outright: "or later" (Google) and "not sooner than" (Anthropic) are not listed.
/// Sources read on 2026-12-31: developers.openai.com/api/docs/deprecations,
/// learn.microsoft.com/azure/foundry/openai/concepts/model-retirement-schedule, aistudio.google.com/docs/deprecations,
/// docs.cloud.google.com/vertex-ai/generative-ai/docs/learn/model-versions, platform.claude.com/docs/en/about-claude/model-deprecations.
/// </summary>
internal static class ModelRetirements
{
    private const int WarningDays = 90;

    private sealed record Entry(string ProviderType, string Model, DateOnly Date, string Successor);

    // In Azure the date depends on the deployment version, which the name does not show; the earliest one is listed.
    private static readonly Entry[] Entries =
    [
        new("OpenAI", "gpt-4.1-nano", new(2026, 10, 23), "gpt-6-luna"),
        new("OpenAI", "gpt-image-1-mini", new(2026, 12, 1), "gpt-image-2.6-flare"),
        new("OpenAI", "gpt-image-1.5", new(2026, 12, 1), "gpt-image-2.6-flare"),
        new("OpenAI", "chatgpt-image-latest", new(2026, 12, 1), "gpt-image-2.6-flare"),
        new("OpenAI", "gpt-5", new(2026, 12, 11), "gpt-6.2-sol"),
        new("OpenAI", "gpt-5-mini", new(2026, 12, 11), "gpt-6.1-terra"),
        new("OpenAI", "gpt-5-nano", new(2026, 12, 11), "gpt-6-luna"),
        new("OpenAI", "gpt-5-pro", new(2026, 12, 11), "gpt-6.2-sol"),
        new("OpenAI", "o3", new(2026, 12, 11), "gpt-6.2-sol"),
        new("OpenAI", "o3-pro", new(2026, 12, 11), "gpt-6.2-sol"),
        new("OpenAI", "tts-1", new(2027, 1, 6), "gemini-3.8-flash-lite-tts"),
        new("OpenAI", "tts-1-hd", new(2027, 1, 6), "gemini-3.8-flash-lite-tts"),
        new("OpenAI", "gpt-4o-mini-tts", new(2027, 1, 6), "gemini-3.8-flash-lite-tts"),
        new("OpenAI", "gpt-4o", new(2027, 1, 14), "gpt-6-luna"),
        new("OpenAI", "gpt-4o-mini", new(2027, 1, 14), "gpt-6-luna"),
        new("OpenAI", "gpt-4.1", new(2027, 1, 14), "gpt-6-luna"),
        new("OpenAI", "gpt-4.1-mini", new(2027, 1, 14), "gpt-6-luna"),
        new("OpenAI", "gpt-realtime", new(2027, 1, 20), "gpt-realtime-2.1"),
        new("OpenAI", "gpt-realtime-mini", new(2027, 1, 20), "gpt-realtime-2.1-mini"),
        new("OpenAI", "gpt-audio", new(2027, 1, 20), "gpt-audio-1.5"),
        new("OpenAI", "gpt-audio-mini", new(2027, 1, 20), "gpt-audio-1.5"),
        new("OpenAI", "gpt-4o-audio", new(2027, 1, 20), "gpt-audio-1.5"),
        new("OpenAI", "gpt-4o-mini-audio", new(2027, 1, 20), "gpt-audio-1.5"),
        new("OpenAI", "gpt-4o-realtime", new(2027, 1, 20), "gpt-realtime-2.1"),
        new("OpenAI", "gpt-4o-mini-realtime", new(2027, 1, 20), "gpt-realtime-2.1-mini"),
        new("OpenAI", "gpt-4o-mini-transcribe-2025-03-20", new(2027, 1, 20), "gpt-transcribe"),
        new("OpenAI", "gpt-image-2", new(2027, 2, 10), "gpt-image-2.6-flare"),
        new("OpenAI", "whisper-1", new(2027, 2, 26), "gpt-transcribe"),
        new("OpenAI", "gpt-4o-transcribe", new(2027, 2, 26), "gpt-transcribe"),
        new("OpenAI", "gpt-4o-mini-transcribe", new(2027, 2, 26), "gpt-transcribe"),
        new("OpenAI", "gpt-4o-transcribe-diarize", new(2027, 2, 26), "gpt-transcribe"),
        new("OpenAI", "gpt-5.1", new(2027, 4, 1), "gpt-6.2-sol"),
        new("OpenAI", "gpt-5.3-codex", new(2027, 4, 1), "gpt-6.2-sol"),
        new("OpenAI", "gpt-5.4-nano", new(2027, 4, 1), "gpt-6-luna"),
        new("OpenAI", "gpt-realtime-2", new(2027, 6, 1), "gpt-realtime-2.1"),
        new("OpenAI", "gpt-live-1", new(2027, 6, 1), "gpt-live-1.1"),
        new("AzureOpenAI", "gpt-4o", new(2027, 1, 14), "gpt-6-luna"),
        new("AzureOpenAI", "gpt-5", new(2027, 2, 9), "gpt-6-luna"),
        new("AzureOpenAI", "gpt-5-nano", new(2027, 2, 9), "gpt-6-luna"),
        new("AzureOpenAI", "gpt-5-codex", new(2027, 3, 17), "gpt-6.1-sol"),
        new("AzureOpenAI", "tts", new(2027, 1, 20), "Azure Speech"),
        new("AzureOpenAI", "tts-hd", new(2027, 1, 20), "Azure Speech"),
        new("AzureOpenAI", "gpt-4o-mini-tts", new(2027, 1, 20), "Azure Speech"),
        new("AzureOpenAI", "gpt-4o-mini-transcribe", new(2027, 1, 20), "gpt-transcribe"),
        new("AzureOpenAI", "gpt-realtime-2", new(2027, 1, 20), "gpt-realtime-2.1"),
        new("AzureOpenAI", "whisper", new(2027, 2, 26), "gpt-transcribe"),
        new("AzureOpenAI", "gpt-4o-transcribe", new(2027, 2, 26), "gpt-transcribe"),
        new("AzureOpenAI", "gpt-image-1.5", new(2027, 3, 1), "gpt-image-2.6-flare"),
        new("AzureOpenAI", "gpt-image-2", new(2027, 3, 1), "gpt-image-2.6-flare"),
        new("AzureOpenAI", "gpt-image-1-mini", new(2027, 3, 1), "gpt-image-2.6-flare"),
        new("AzureOpenAI", "gpt-realtime", new(2027, 3, 2), "gpt-realtime-2.1"),
        new("AzureOpenAI", "gpt-audio", new(2027, 3, 2), "gpt-audio-1.5"),
        new("AzureOpenAI", "gpt-realtime-mini", new(2027, 4, 6), "gpt-realtime-2.1-mini"),
        new("AzureOpenAI", "gpt-audio-mini", new(2027, 4, 6), "gpt-audio-1.5"),
        new("AzureOpenAI", "gpt-5-pro", new(2027, 4, 7), "gpt-6.2-sol"),
        new("AzureOpenAI", "gpt-4.1", new(2027, 4, 14), "gpt-6-luna"),
        new("AzureOpenAI", "gpt-4.1-mini", new(2027, 4, 14), "gpt-6-luna"),
        new("AzureOpenAI", "gpt-4.1-nano", new(2027, 4, 14), "gpt-6-luna"),
        new("AzureOpenAI", "gpt-4o-mini", new(2027, 4, 14), "gpt-6-luna"),
        new("AzureOpenAI", "gpt-4o-transcribe-diarize", new(2027, 4, 15), "gpt-transcribe or Azure Transcribe (tells speakers apart)"),
        new("AzureOpenAI", "gpt-5.1-codex", new(2027, 5, 15), "gpt-6.2-sol"),
        new("AzureOpenAI", "gpt-5.1-codex-mini", new(2027, 5, 15), "gpt-6.1-terra"),
        new("AzureOpenAI", "gpt-5.1-codex-max", new(2027, 5, 18), "gpt-6.2-sol"),
        new("AzureOpenAI", "gpt-5.2", new(2027, 6, 8), "gpt-6.2-sol"),
        new("AzureOpenAI", "gpt-5-mini", new(2027, 7, 13), "gpt-6-luna"),
        new("AzureOpenAI", "gpt-5.1", new(2027, 7, 13), "gpt-6-luna"),
        new("AzureOpenAI", "gpt-5.2-codex", new(2027, 7, 13), "gpt-6.2-sol"),
        new("Vertex", "gemini-2.5-pro", new(2026, 10, 20), "gemini-4-hydrogen"),
        new("Vertex", "gemini-2.5-flash", new(2026, 10, 20), "gemini-3.8-flash"),
        new("Vertex", "gemini-2.5-flash-lite", new(2026, 10, 20), "gemini-3.8-flash"),
        new("Vertex", "gemini-3.6-flash", new(2027, 1, 28), "gemini-helium or gpt-6-luna"),
        new("Vertex", "gemini-3.7-flash", new(2027, 1, 28), "gemini-3.8-flash or gemini-4-hydrogen"),
        new("Vertex", "gemini-2.5-flash-image", new(2027, 3, 15), "gemini-3.1-flash-lite-image"),
        new("Vertex", "gemini-live-2.5-flash-native-audio", new(2027, 3, 31), "gemini-3.8-live"),
        new("Vertex", "text-embedding-004", new(2027, 4, 1), "gemini-embedding-001 (requires reindexing)"),
        new("Vertex", "multimodalembedding@001", new(2027, 4, 1), "none named by Google"),
        new("Vertex", "text-embedding-005", new(2027, 4, 1), "gemini-embedding-001 (requires reindexing)"),
        new("Vertex", "text-multilingual-embedding-002", new(2027, 4, 1), "gemini-embedding-001 (requires reindexing)"),
        new("GeminiApi", "gemini-2.5-pro", new(2026, 12, 1), "gemini-3.8-flash (Google redirects there)"),
        new("GeminiApi", "gemini-2.5-flash", new(2026, 12, 1), "gemini-3.5-flash-lite (Google redirects there)"),
        new("GeminiApi", "gemini-4-argon", new(2026, 12, 15), "gemini-4-carbon (Google redirects there; new projects get an error)"),
        new("GeminiApi", "gemini-2.5-flash-preview-tts", new(2027, 1, 30), "gemini-3.8-flash-lite-tts"),
        new("GeminiApi", "gemini-2.5-pro-preview-tts", new(2027, 1, 30), "gemini-3.8-flash-tts"),
        new("GeminiApi", "gemini-3.1-flash-tts-preview", new(2027, 1, 30), "gemini-3.8-flash-lite-tts"),
        new("GeminiApi", "gemini-2.5-flash-image", new(2027, 3, 15), "gemini-3.1-flash-lite-image"),
        new("GeminiApi", "gemini-2.5-flash-native-audio-preview-12-2025", new(2027, 3, 31), "gemini-live-1"),
        new("GeminiApi", "gemini-3.1-flash-lite", new(2027, 5, 7), "gemini-3.5-flash-lite"),
        new("Anthropic", "claude-opus-4-1", new(2026, 8, 5), "claude-opus-5-6"),
        new("Anthropic", "claude-sonnet-4-5", new(2026, 11, 30), "claude-sonnet-5-6"),
        new("Anthropic", "claude-opus-4-5", new(2027, 1, 22), "claude-opus-5-6"),
    ];

    public static IEnumerable<string> Warnings(ZiarnoOptions options, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var used = options.Models.Select(m => (Alias: m.Key, m.Value.Provider, m.Value.Model, m.Value.Local))
            .Concat(options.Embeddings.Select(e => (Alias: e.Key, e.Value.Provider, e.Value.Model, e.Value.Local)));
        foreach (var (alias, provider, configured, local) in used)
        {
            if (local || string.IsNullOrWhiteSpace(configured) || string.IsNullOrWhiteSpace(provider)
                || !options.Providers.TryGetValue(provider, out var settings))
            {
                continue;
            }

            var model = ZiarnoCatalog.MapRetired(options, configured, []);
            if (Find(settings.Type, model) is not { } entry || entry.Date.DayNumber - today.DayNumber is var days && days > WarningDays)
            {
                continue;
            }

            var date = entry.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            yield return days > 0
                ? $"Model '{alias}' ({model}): the provider shuts it down on {date} (days left: {days}). Successor: {entry.Successor}."
                : $"Model '{alias}' ({model}): the provider shut it down on {date}, calls may fail. Successor: {entry.Successor}.";
        }
    }

    private static Entry? Find(string? providerType, string model)
    {
        // A dated version can have its own date, earlier than the one of the model.
        return Named(model.Trim().ToLowerInvariant()) ?? Named(KnownModelPricing.NormalizeModelId(model).BaseModelId);

        Entry? Named(string name) => Entries.FirstOrDefault(e => string.Equals(e.ProviderType, providerType?.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(e.Model, name, StringComparison.Ordinal));
    }
}
