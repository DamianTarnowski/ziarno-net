using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.AI;

namespace Ziarno;

/// <summary>One line spoken by a character inside a narration scene.</summary>
/// <param name="Speaker">Character name from the task's cast (<c>Speech:TextToSpeech:{task}:Voices</c>) or a provider voice.</param>
/// <param name="Text">Text of the line, read aloud.</param>
/// <param name="Language">Optional language code of the line (e.g. <c>en-US</c> in a language lesson); null — the task's language.</param>
[Experimental(ZiarnoDiagnostics.Video)]
public sealed record NarrationLine(string Speaker, string Text, string? Language = null);

/// <summary>One scene of a narration script: the synchronization unit of a video made from code, or of a chapter of an audio lesson.</summary>
/// <param name="Id">Unique scene identifier (e.g. <c>scene-1</c>).</param>
/// <param name="Lines">Lines spoken by characters in this scene (at least one).</param>
/// <param name="Title">Optional chapter title (for the WebVTT chapter track).</param>
/// <param name="PauseAfter">Silence after the scene, before the next one; null — <see cref="NarrationOptions.DefaultScenePause"/> or <see cref="NarrationScript.DefaultScenePause"/>.</param>
[Experimental(ZiarnoDiagnostics.Video)]
public sealed record NarrationScene(
    string Id,
    IReadOnlyList<NarrationLine> Lines,
    string? Title = null,
    TimeSpan? PauseAfter = null);

/// <summary>Script of a multi-scene narration recording.</summary>
/// <param name="Scenes">Scenes in playback order.</param>
/// <param name="DefaultScenePause">Default silence between scenes (400 ms when set neither in the options nor in the scene).</param>
[Experimental(ZiarnoDiagnostics.Video)]
public sealed record NarrationScript(
    IReadOnlyList<NarrationScene> Scenes,
    TimeSpan? DefaultScenePause = null);

/// <summary>Time range of one line on the timeline of the whole recording.</summary>
/// <param name="SceneId">Scene identifier.</param>
/// <param name="LineIndex">Index of the line in the scene (from 0).</param>
/// <param name="Speaker">Character that speaks the line.</param>
/// <param name="Text">Text of the line.</param>
/// <param name="Start">Start of the line on the timeline of the whole recording.</param>
/// <param name="End">End of the line on the timeline of the whole recording.</param>
[Experimental(ZiarnoDiagnostics.Video)]
public sealed record NarrationCue(
    string SceneId,
    int LineIndex,
    string Speaker,
    string Text,
    TimeSpan Start,
    TimeSpan End);

/// <summary>Exact scene time computed from its PCM samples, and estimated time ranges of the lines inside the scene.</summary>
/// <param name="Id">Scene identifier.</param>
/// <param name="Title">Scene title or null.</param>
/// <param name="Start">Exact start of the scene on the timeline of the whole recording (to the PCM sample).</param>
/// <param name="End">Exact end of the scene's audio on the timeline of the whole recording (before the silence between scenes).</param>
/// <param name="AudioDuration">Duration of the scene's audio alone.</param>
/// <param name="ModelAlias">Alias of the synthesis model that recorded this scene.</param>
/// <param name="Cost">Synthesis cost of this scene (0 when the model has no pricing).</param>
/// <param name="Cues">Time ranges of the lines of this scene, divided in proportion to the spoken characters.</param>
[Experimental(ZiarnoDiagnostics.Video)]
public sealed record NarrationSceneTiming(
    string Id,
    string? Title,
    TimeSpan Start,
    TimeSpan End,
    TimeSpan AudioDuration,
    string? ModelAlias,
    decimal Cost,
    IReadOnlyList<NarrationCue> Cues)
{
    /// <summary>
    /// Whether the scene's audio comes from <see cref="NarrationOptions.CompletedScenes"/> (paid for in an earlier call) and not from new
    /// synthesis. The <see cref="Cost"/> of such a scene is the cost from that earlier call.
    /// </summary>
    public bool Reused { get; init; }
}

/// <summary>
/// Recorded audio of one scene, used to resume a narration without paying again for finished scenes:
/// <see cref="NarrationException.CompletedScenes"/> carries it and the application passes it back in <see cref="NarrationOptions.CompletedScenes"/>.
/// </summary>
/// <param name="SceneId">Scene identifier.</param>
/// <param name="Lines">Lines from which the audio was made; the scene is reused only when the lines are the same.</param>
/// <param name="Audio">Scene audio as PCM16 at the sample rate and channel count returned by the provider (before conversion).</param>
/// <param name="ModelAlias">Alias of the synthesis model that recorded the scene.</param>
/// <param name="Cost">Synthesis cost of this scene.</param>
/// <param name="Currency">Currency of the cost or null.</param>
[Experimental(ZiarnoDiagnostics.Video)]
public sealed record NarrationSceneAudio(
    string SceneId,
    IReadOnlyList<NarrationLine> Lines,
    PcmAudio Audio,
    string? ModelAlias,
    decimal Cost,
    string? Currency)
{
    /// <summary>Silence that Ziarno added between the lines of the scene, used for the times of the subtitles.</summary>
    public TimeSpan Pauses { get; init; }
}

/// <summary>
/// Error while recording a script: carries the scenes recorded and paid for before the error, and the place where recording stopped.
/// To resume, set <c>options.CompletedScenes = ex.CompletedScenes</c> and call <see cref="Narration.NarrateAsync"/> again with the same
/// script; finished scenes are neither synthesized nor paid for a second time. The original error (e.g. <see cref="LlmException"/>) is in
/// <see cref="Exception.InnerException"/>. Cancellation by the caller is not wrapped.
/// </summary>
[Experimental(ZiarnoDiagnostics.Video)]
public sealed class NarrationException : Exception
{
    public NarrationException(string message, Exception innerException, int failedSceneIndex, string failedSceneId,
        IReadOnlyList<NarrationSceneAudio> completedScenes)
        : base(message, innerException)
    {
        FailedSceneIndex = failedSceneIndex;
        FailedSceneId = failedSceneId;
        CompletedScenes = completedScenes;
    }

    /// <summary>
    /// Index of the scene (from 0) at which recording stopped. When the audio of this scene arrived and is paid for but could not be
    /// appended (e.g. the cost is in another currency), the scene is already in <see cref="CompletedScenes"/>.
    /// </summary>
    public int FailedSceneIndex { get; }

    /// <summary>Identifier of the scene at which recording stopped.</summary>
    public string FailedSceneId { get; }

    /// <summary>Scenes finished before the error (recorded in this call or passed in <see cref="NarrationOptions.CompletedScenes"/>).</summary>
    public IReadOnlyList<NarrationSceneAudio> CompletedScenes { get; }

    /// <summary>Total cost of the finished scenes (including reused ones).</summary>
    public decimal CompletedCost => CompletedScenes.Sum(static s => s.Cost);
}

/// <summary>Settings of the multi-scene narrator <see cref="Narration.NarrateAsync"/>.</summary>
[Experimental(ZiarnoDiagnostics.Video)]
public sealed class NarrationOptions
{
    /// <summary>Default silence between consecutive scenes (400 ms).</summary>
    public static readonly TimeSpan DefaultPauseBetweenScenes = TimeSpan.FromMilliseconds(400);

#pragma warning disable MEAI001 // speech synthesis in MEAI carries MEAI001; the whole Narration area is [Experimental(ZIARNO019)]
    /// <summary>Additional speech synthesis options passed to <c>ai.TextToSpeech(task)</c> (style instruction, tempo, language, cast).</summary>
    public ZiarnoTextToSpeechOptions? SpeechOptions { get; set; }
#pragma warning restore MEAI001

    /// <summary>Silence inserted between scenes when a scene does not set <see cref="NarrationScene.PauseAfter"/>; null — from the script, or 400 ms.</summary>
    public TimeSpan? DefaultScenePause { get; set; }

    /// <summary>Silence between lines inside a scene (when lines are synthesized separately and joined); null — from <see cref="SpeechOptions"/> or the task.</summary>
    public int? IntraScenePauseMs { get; set; }

    /// <summary>
    /// Scenes recorded earlier (from <see cref="NarrationException.CompletedScenes"/>): a script scene with the same <c>Id</c> and the same
    /// lines takes its audio from here, without a synthesis call. A change of cast or synthesis options is not checked; do not pass old
    /// scenes in that case.
    /// </summary>
    public IReadOnlyList<NarrationSceneAudio>? CompletedScenes { get; set; }
}

/// <summary>
/// Finished multi-scene narration recording as WAV, with an exact scene timeline, WebVTT subtitles and chapters.
/// </summary>
[Experimental(ZiarnoDiagnostics.Video)]
public sealed record NarrationResult(
    byte[] WavBytes,
    int SampleRate,
    int Channels,
    TimeSpan TotalDuration,
    IReadOnlyList<NarrationSceneTiming> Scenes,
    IReadOnlyList<NarrationCue> Cues,
    decimal Cost,
    string? Currency)
{
    /// <summary>
    /// Exports subtitles in the <c>WEBVTT</c> format with scene comments (<c>NOTE scene:…</c>) and optional voice tags
    /// <c>&lt;v Speaker&gt;</c>, for an HTML5 player or a video made from code.
    /// </summary>
    public string ToWebVtt(bool includeVoiceTags = true)
    {
        var sb = new StringBuilder(256 + (Cues.Count * 96));
        sb.Append("WEBVTT\n\n");
        foreach (var scene in Scenes)
        {
            sb.Append("NOTE scene:").Append(SanitizeNote(scene.Id));
            if (!string.IsNullOrWhiteSpace(scene.Title))
            {
                sb.Append(" — ").Append(SanitizeNote(scene.Title!));
            }

            sb.Append("\n\n");
            foreach (var cue in scene.Cues)
            {
                sb.Append(SanitizeCueId(scene.Id)).Append('-').Append((cue.LineIndex + 1).ToString(CultureInfo.InvariantCulture)).Append('\n');
                sb.Append(FormatVttTimestamp(cue.Start)).Append(" --> ").Append(FormatVttTimestamp(cue.End)).Append('\n');
                if (includeVoiceTags)
                {
                    sb.Append("<v ").Append(EscapeVttVoice(cue.Speaker)).Append('>');
                }

                sb.Append(EscapeVttText(cue.Text)).Append("\n\n");
            }
        }

        return sb.ToString();
    }

    /// <summary>Exports a <c>WEBVTT</c> chapter track (<c>&lt;track kind="chapters"&gt;</c>) with one entry per scene.</summary>
    public string ToChaptersWebVtt()
    {
        var sb = new StringBuilder(128 + (Scenes.Count * 80));
        sb.Append("WEBVTT\n\n");
        foreach (var scene in Scenes)
        {
            sb.Append(SanitizeCueId(scene.Id)).Append('\n');
            sb.Append(FormatVttTimestamp(scene.Start)).Append(" --> ").Append(FormatVttTimestamp(scene.End)).Append('\n');
            sb.Append(EscapeVttText(string.IsNullOrWhiteSpace(scene.Title) ? scene.Id : scene.Title!)).Append("\n\n");
        }

        return sb.ToString();
    }

    internal static string FormatVttTimestamp(TimeSpan time)
    {
        var clamped = time < TimeSpan.Zero ? TimeSpan.Zero : time;
        var totalMs = (long)Math.Round(clamped.TotalMilliseconds, MidpointRounding.AwayFromZero);
        var hours = totalMs / 3_600_000;
        var minutes = (totalMs / 60_000) % 60;
        var seconds = (totalMs / 1_000) % 60;
        var millis = totalMs % 1_000;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{hours:00}:{minutes:00}:{seconds:00}.{millis:000}");
    }

    private static string SanitizeCueId(string id) => id.Replace("-->", "--", StringComparison.Ordinal).Replace('\n', '_').Replace('\r', '_');

    private static string SanitizeNote(string text) => text.Replace("-->", "--", StringComparison.Ordinal).Replace('\n', ' ').Replace('\r', ' ').Trim();

    private static string EscapeVttVoice(string speaker) =>
        speaker.Replace('&', '+').Replace('<', '(').Replace('>', ')').Replace('\n', ' ').Replace('\r', ' ').Trim();

    private static string EscapeVttText(string text)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();
        while (normalized.Contains("\n\n", StringComparison.Ordinal))
        {
            normalized = normalized.Replace("\n\n", "\n", StringComparison.Ordinal);
        }

        return normalized
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
    }
}

/// <summary>
/// Narrator with a timeline: makes one <c>ai.TextToSpeech(task)</c> call per scene (cast from the task, native two-voice dialog in Azure
/// SSML and Gemini TTS), determines the duration of each scene to the PCM sample, distributes the subtitles of the lines in proportion to
/// the spoken characters, and assembles a lossless WAV file with silence between scenes.
/// </summary>
[Experimental(ZiarnoDiagnostics.Video)]
public static class Narration
{
    /// <summary>
    /// Records the script scene by scene and returns a lossless WAV file with the scene timeline, subtitles and cost. A scene error
    /// (synthesis, audio format, currency) ends in a <see cref="NarrationException"/> with the finished scenes; resuming through
    /// <see cref="NarrationOptions.CompletedScenes"/> does not pay again for scenes recorded before the error.
    /// </summary>
    public static async Task<NarrationResult> NarrateAsync(
        this IZiarno ai,
        string ttsTask,
        NarrationScript script,
        NarrationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ai);
        ArgumentException.ThrowIfNullOrWhiteSpace(ttsTask);
        ArgumentNullException.ThrowIfNull(script);
        ValidateScript(script, options);

#pragma warning disable MEAI001 // speech synthesis in MEAI carries MEAI001; Narration has its own [Experimental(ZIARNO019)]
        var tts = ai.TextToSpeech(ttsTask);
        var defaultPause = options?.DefaultScenePause ?? script.DefaultScenePause ?? NarrationOptions.DefaultPauseBetweenScenes;

        var pcmChunks = new List<(PcmAudio Audio, int SilenceAfterBytes)>(script.Scenes.Count);
        var sceneTimings = new List<NarrationSceneTiming>(script.Scenes.Count);
        var completed = new List<NarrationSceneAudio>(script.Scenes.Count);
        var allCues = new List<NarrationCue>();

        int targetSampleRate = 0;
        int targetChannels = 1;
        long cumulativeBytes = 0;
        decimal totalCost = 0m;
        string? currency = null;

        for (var i = 0; i < script.Scenes.Count; i++)
        {
            var scene = script.Scenes[i];
            var ttsOptions = CloneSpeechOptions(options?.SpeechOptions, options?.IntraScenePauseMs);
            NarrationSceneAudio sceneAudio;
            var reused = false;
            var otherCurrency = false;
            try
            {
                if (FindCompleted(options?.CompletedScenes, scene) is { } previous)
                {
                    sceneAudio = previous;
                    reused = true;
                }
                else
                {
                    var turns = scene.Lines
                        .Select(static l => new SpeechTurn(l.Speaker.Trim(), l.Text.Trim())
                        {
                            Language = string.IsNullOrWhiteSpace(l.Language) ? null : l.Language.Trim(),
                        })
                        .ToList();

                    using var scope = UsageScope.Begin();
                    var response = await tts.GetDialogAudioAsync(turns, ttsOptions, cancellationToken).ConfigureAwait(false);

                    // The records also hold models that were paid for and then failed over; the response knows only the cost of the one that answered.
                    // All of it is charged once the response arrives, so the scene is added to the finished ones before anything else can fail.
                    var charged = scope.CostByCurrency.Where(static c => c.Value > 0m).ToList();
                    var sceneCost = charged.Count == 1 ? charged[0].Value : response.GetCost() ?? 0m;
                    otherCurrency = charged.Count > 1;
                    var sceneCurrency = (charged.Count == 1 ? charged[0].Key : null)
                        ?? (response.AdditionalProperties?.TryGetValue(ZiarnoKeys.Currency, out var currObj) == true ? currObj as string : null)
                        ?? scope.Records.FirstOrDefault(static r => r.Currency is not null)?.Currency;
                    var rawAudio = response.GetAudio();
                    var rawPcm = SpeechAudio.ToPcm(rawAudio.Data.Span, rawAudio.MediaType);
                    sceneAudio = new NarrationSceneAudio(scene.Id, [.. scene.Lines], rawPcm, response.GetModelAlias(), sceneCost, sceneCurrency)
                    {
                        Pauses = TimeSpan.FromMilliseconds(response.AdditionalProperties?.TryGetValue(ZiarnoKeys.SpeechPausesMs, out var added) == true && added is long ms ? ms : 0),
                    };
                }

                completed.Add(sceneAudio);

                if (otherCurrency)
                {
                    throw new InvalidOperationException(
                        $"Scene '{scene.Id}' was billed in more than one currency (a model was charged before the failover) — costs in different currencies cannot be added up.");
                }

                if (totalCost > 0m && sceneAudio.Cost > 0m && currency is not null && sceneAudio.Currency is not null
                    && !string.Equals(currency, sceneAudio.Currency, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Scene '{scene.Id}' was billed in currency '{sceneAudio.Currency}' and an earlier one in '{currency}' — costs in different currencies cannot be added up.");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                throw new NarrationException(
                    $"Narration stopped at scene '{scene.Id}' (#{i}): {ex.Message} Finished scenes: {completed.Count} — resume through NarrationOptions.CompletedScenes.",
                    ex,
                    i,
                    scene.Id,
                    [.. completed]);
            }

            var pcm = sceneAudio.Audio;
            if (i == 0)
            {
                targetSampleRate = pcm.SampleRate;
                targetChannels = Math.Max(1, pcm.Channels);
            }
            else
            {
                // The next scene comes from another model (failover to another provider): the first scene sets the common format of the whole recording.
                pcm = ConvertChannels(pcm, targetChannels);
                if (pcm.SampleRate != targetSampleRate)
                {
                    pcm = PcmResampler.Resample(pcm, targetSampleRate);
                }
            }

            var bytesPerFrame = 2 * targetChannels;
            var bytesPerSecond = (double)targetSampleRate * bytesPerFrame;
            var sceneStart = TimeSpan.FromSeconds(cumulativeBytes / bytesPerSecond);
            var sceneEnd = TimeSpan.FromSeconds((cumulativeBytes + pcm.Data.Length) / bytesPerSecond);
            var sceneDuration = sceneEnd - sceneStart;

            var cues = BuildSceneCues(scene, ttsOptions.StripMarkdown, sceneStart, sceneEnd, sceneAudio.Pauses);
            allCues.AddRange(cues);

            if (sceneAudio.Cost > 0m && (totalCost == 0m || currency is null))
            {
                currency = sceneAudio.Currency ?? currency;
            }
            else
            {
                currency ??= sceneAudio.Currency;
            }

            totalCost += sceneAudio.Cost;

            sceneTimings.Add(new NarrationSceneTiming(
                Id: scene.Id,
                Title: scene.Title,
                Start: sceneStart,
                End: sceneEnd,
                AudioDuration: sceneDuration,
                ModelAlias: sceneAudio.ModelAlias,
                Cost: sceneAudio.Cost,
                Cues: cues) { Reused = reused });

            var silenceAfterBytes = 0;
            if (i < script.Scenes.Count - 1)
            {
                var pause = scene.PauseAfter ?? defaultPause;
                var silenceSamples = (int)Math.Round(targetSampleRate * pause.TotalSeconds, MidpointRounding.AwayFromZero);
                silenceAfterBytes = Math.Max(0, silenceSamples) * bytesPerFrame;
            }

            pcmChunks.Add((pcm, silenceAfterBytes));
            cumulativeBytes += pcm.Data.Length + silenceAfterBytes;
        }
#pragma warning restore MEAI001

        var mergedBytes = new byte[checked((int)cumulativeBytes)];
        var writeOffset = 0;
        foreach (var (audio, silenceAfterBytes) in pcmChunks)
        {
            audio.Data.CopyTo(mergedBytes, writeOffset);
            writeOffset += audio.Data.Length + silenceAfterBytes; // zeros in the array = PCM16 silence
        }

        var mergedPcm = new PcmAudio(mergedBytes, targetSampleRate, targetChannels);
        return new NarrationResult(
            WavBytes: SpeechAudio.ToWav(mergedPcm),
            SampleRate: targetSampleRate,
            Channels: targetChannels,
            TotalDuration: mergedPcm.Duration,
            Scenes: sceneTimings,
            Cues: allCues,
            Cost: totalCost,
            Currency: currency);
    }

    /// <summary>A finished scene with the same Id and the same lines (speaker, text and language are compared), or null.</summary>
    private static NarrationSceneAudio? FindCompleted(IReadOnlyList<NarrationSceneAudio>? completedScenes, NarrationScene scene)
    {
        if (completedScenes is null)
        {
            return null;
        }

        foreach (var candidate in completedScenes)
        {
            if (candidate is not null
                && string.Equals(candidate.SceneId, scene.Id, StringComparison.Ordinal)
                && candidate.Audio is { SampleRate: > 0, Channels: > 0 }
                && candidate.Lines is not null
                && candidate.Lines.SequenceEqual(scene.Lines))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Converts the scene to the channel count of the whole recording: mono → several channels by duplication (lossless), several channels →
    /// mono or another layout by averaging. This way a different channel count does not fail the narration after the scene is paid for.
    /// </summary>
    private static PcmAudio ConvertChannels(PcmAudio input, int targetChannels)
    {
        var sourceChannels = Math.Max(1, input.Channels);
        if (sourceChannels == targetChannels)
        {
            return input;
        }

        var frames = input.Data.Length / (2 * sourceChannels);
        var output = new byte[frames * 2 * targetChannels];
        var inSpan = input.Data.AsSpan();
        var outSpan = output.AsSpan();
        for (var f = 0; f < frames; f++)
        {
            var sum = 0;
            for (var ch = 0; ch < sourceChannels; ch++)
            {
                sum += System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(inSpan.Slice(((f * sourceChannels) + ch) * 2, 2));
            }

            var value = (short)Math.Round((double)sum / sourceChannels, MidpointRounding.AwayFromZero);
            for (var ch = 0; ch < targetChannels; ch++)
            {
                System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(outSpan.Slice(((f * targetChannels) + ch) * 2, 2), value);
            }
        }

        return new PcmAudio(output, input.SampleRate, targetChannels);
    }

    private static void ValidateScript(NarrationScript script, NarrationOptions? options)
    {
        if (script.Scenes is null || script.Scenes.Count == 0)
        {
            throw new ArgumentException("The narration script must contain at least one scene.", nameof(script));
        }

        if (script.DefaultScenePause is { } scriptPause && scriptPause < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(script), "DefaultScenePause must not be negative.");
        }

        if (options?.DefaultScenePause is { } optPause && optPause < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "DefaultScenePause must not be negative.");
        }

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < script.Scenes.Count; i++)
        {
            var scene = script.Scenes[i] ?? throw new ArgumentException($"Scene #{i} is null.", nameof(script));
            if (string.IsNullOrWhiteSpace(scene.Id))
            {
                throw new ArgumentException($"Scene #{i} has no Id.", nameof(script));
            }

            if (!seenIds.Add(scene.Id))
            {
                throw new ArgumentException($"Duplicate scene identifier '{scene.Id}'.", nameof(script));
            }

            if (scene.PauseAfter is { } pauseAfter && pauseAfter < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(script), $"Scene '{scene.Id}': PauseAfter must not be negative.");
            }

            if (scene.Lines is null || scene.Lines.Count == 0)
            {
                throw new ArgumentException($"Scene '{scene.Id}' must contain at least one line.", nameof(script));
            }

            for (var j = 0; j < scene.Lines.Count; j++)
            {
                var line = scene.Lines[j] ?? throw new ArgumentException($"Scene '{scene.Id}': line #{j} is null.", nameof(script));
                if (string.IsNullOrWhiteSpace(line.Speaker))
                {
                    throw new ArgumentException($"Scene '{scene.Id}', line #{j}: the character name (Speaker) is missing.", nameof(script));
                }

                if (string.IsNullOrWhiteSpace(line.Text))
                {
                    throw new ArgumentException($"Scene '{scene.Id}', line #{j}: the text of the line is empty.", nameof(script));
                }
            }
        }
    }

    [Experimental("MEAI001")]
    private static ZiarnoTextToSpeechOptions CloneSpeechOptions(ZiarnoTextToSpeechOptions? source, int? intraScenePauseMs)
    {
        var copy = source?.Copy() ?? new ZiarnoTextToSpeechOptions();
        copy.AudioFormat = "wav"; // always lossless PCM/WAV, to compute the scene time exactly and to concatenate
        if (intraScenePauseMs is int pauseMs)
        {
            copy.PauseMs = pauseMs;
        }

        return copy;
    }

    private static List<NarrationCue> BuildSceneCues(NarrationScene scene, bool stripMarkdown, TimeSpan sceneStart, TimeSpan sceneEnd, TimeSpan pauses)
    {
        // Build subtitles from the text sent to the narrator. Empty lines have no recorded duration.
        var lines = scene.Lines
            .Select((line, index) => (Index: index, Speaker: line.Speaker.Trim(), Text: stripMarkdown ? SpeechText.ToSpeakable(line.Text) : line.Text.Trim()))
            .Where(static line => line.Text.Length > 0)
            .ToList();
        var count = lines.Count;
        var cues = new List<NarrationCue>(count);
        var weights = new long[count];
        long totalWeight = 0;
        for (var i = 0; i < count; i++)
        {
            var w = Math.Max(1, CountSpokenChars(lines[i].Text));
            weights[i] = w;
            totalWeight += w;
        }

        var totalTicks = Math.Max(0L, (sceneEnd - sceneStart).Ticks);
        var gapCount = Math.Max(0, count - 1);
        var perGapTicks = gapCount > 0 && pauses > TimeSpan.Zero
            ? Math.Min(pauses.Ticks, totalTicks / 2) / gapCount
            : 0L;
        var spokenTicks = Math.Max(0L, totalTicks - (perGapTicks * gapCount));
        long cumulativeWeight = 0;
        var currentStart = sceneStart;

        for (var i = 0; i < count; i++)
        {
            cumulativeWeight += weights[i];
            var cueEnd = i == count - 1
                ? sceneEnd
                : sceneStart
                    + TimeSpan.FromTicks((long)Math.Round((double)spokenTicks * cumulativeWeight / totalWeight, MidpointRounding.AwayFromZero) + (perGapTicks * i));
            if (cueEnd < currentStart)
            {
                cueEnd = currentStart;
            }

            var line = lines[i];
            cues.Add(new NarrationCue(scene.Id, line.Index, line.Speaker, line.Text, currentStart, cueEnd));
            currentStart = i < count - 1 ? TimeSpan.FromTicks(Math.Min(sceneEnd.Ticks, cueEnd.Ticks + perGapTicks)) : cueEnd;
        }

        return cues;
    }

    private static int CountSpokenChars(string text)
    {
        var count = 0;
        foreach (var ch in text)
        {
            if (!char.IsWhiteSpace(ch))
            {
                count++;
            }
        }

        return count;
    }
}
