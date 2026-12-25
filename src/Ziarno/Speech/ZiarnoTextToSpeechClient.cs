using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Ziarno.Providers;

namespace Ziarno.Speech;

/// <summary>
/// Client of a speech synthesis task: cast from configuration (character → provider voice), failover of the whole recording to the next
/// model (a recording never mixes providers, so the same character speaks with one voice), retries, task timeout, budget, usage record and
/// trace. A dialog is recorded natively at a provider that supports it (Azure SSML, Gemini for two characters; a long one in parts according
/// to the provider's limits), otherwise line by line, concatenated losslessly with a silent pause.
/// </summary>
internal sealed partial class ZiarnoTextToSpeechClient(
    TextToSpeechTaskRoute route,
    Func<SpeechModelRoute, ITextToSpeechClient> providerClient,
    Func<SpeechModelRoute, SpeechCapabilities> capabilities,
    SpeechRunner runner,
    TimeProvider time,
    ILogger logger) : ITextToSpeechClient
{
    private readonly TextToSpeechClientMetadata _metadata = new("ziarno", null, route.Primary.ModelId);

    public async Task<TextToSpeechResponse> GetAudioAsync(string text, TextToSpeechOptions? options = null, CancellationToken cancellationToken = default)
    {
        var request = Request.From(route, text, options);
        LlmException? last = null;
        var order = runner.Order(route.Candidates);
        var eligible = order.Where(c => Fits(c, request, out _)).ToList();
        if (eligible.Count == 0)
        {
            Fits(order[0], request, out var reason);
            throw new NotSupportedException($"Ziarno: synthesis task '{route.Task}' — no model meets the request: {reason}.");
        }

        for (var i = 0; i < eligible.Count; i++)
        {
            var model = eligible[i];
            var started = time.GetTimestamp();
            using var activity = runner.StartActivity(model);
            Budgets.BudgetReservation? reservation = null;
            var progress = new Progress();
            decimal settled = 0;
            try
            {
                // Inside the try: a budget exceeded with an expensive model is a failover to a cheaper fallback (as in chat).
                reservation = await runner.ReserveAsync(model, () => Estimate(request, Tokens.TokenEstimator.ForProviderType(model.ProviderType)), cancellationToken).ConfigureAwait(false);
                var audio = await SynthesizeAsync(model, request, progress, i < eligible.Count - 1, cancellationToken).ConfigureAwait(false);
                var record = await runner.SuccessAsync(model, progress.Usage, (long)audio.Duration.TotalMilliseconds, time.GetElapsedTime(started), activity)
                    .ConfigureAwait(false);
                settled = record.Cost ?? 0;
                var result = Response(model, audio, progress.Usage, record);
                if (progress.Pauses > TimeSpan.Zero)
                {
                    result.AdditionalProperties![ZiarnoKeys.SpeechPausesMs] = (long)progress.Pauses.TotalMilliseconds;
                }

                return result;
            }
            catch (LlmException ex)
            {
                var failover = SpeechRunner.CanFailover(ex);
                settled = await runner.FailureAsync(model, ex, progress.Usage, time.GetElapsedTime(started), activity, failover).ConfigureAwait(false);
                if (!failover)
                {
                    throw;
                }

                last = ex;
            }
            catch (Exception ex) when (progress.Usage is not null)
            {
                // Cancellation in the middle of a dialog or audio that cannot be read: the lines already recorded are paid for.
                settled = await runner.PaidFailureAsync(model, ex, progress.Usage, time.GetElapsedTime(started), activity).ConfigureAwait(false);
                throw;
            }
            finally
            {
                await runner.SettleAsync(reservation, settled).ConfigureAwait(false);
            }
        }

        throw last!;
    }

    /// <summary>
    /// Streaming speech synthesis: by default (without <see cref="ZiarnoTextToSpeechOptions.StreamBySentence"/>) one complete recording in MEAI
    /// updates; with <see cref="ZiarnoTextToSpeechOptions.StreamBySentence"/> = <c>true</c> progressive chunks at sentence boundaries. Failover
    /// works before the first chunk is emitted; after that the model stays fixed (one voice in the whole stream), and the consumed chunks are
    /// settled exactly on an error, cancellation or early exit.
    /// </summary>
    public async IAsyncEnumerable<TextToSpeechResponseUpdate> GetStreamingAudioAsync(
        string text, TextToSpeechOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (options is not ZiarnoTextToSpeechOptions { StreamBySentence: true })
        {
            var response = await GetAudioAsync(text, options, cancellationToken).ConfigureAwait(false);
            foreach (var update in response.ToTextToSpeechResponseUpdates())
            {
                yield return update;
            }

            yield break;
        }

        var request = Request.From(route, text, options);
        var order = runner.Order(route.Candidates);
        var eligible = order.Where(c => Fits(c, request, out _)).ToList();
        if (eligible.Count == 0)
        {
            Fits(order[0], request, out var reason);
            throw new NotSupportedException($"Ziarno: synthesis task '{route.Task}' — no model meets the request: {reason}.");
        }

        // Phase 1: choose the model and synthesize the first chunk (with full failover and a budget reservation, before anything is sent to the consumer).
        var capturedPayer = Budgets.LlmBudget.Subject;
        StreamSession? chosen = null;
        LlmException? last = null;
        for (var i = 0; i < eligible.Count; i++)
        {
            var model = eligible[i];
            var caps = capabilities(model);
            var chunks = SplitForStreaming(request, caps);
            var started = time.GetTimestamp();
            var activity = runner.StartActivity(model);
            Budgets.BudgetReservation? reservation = null;
            var progress = new Progress();
            decimal settled = 0;
            var handoff = false;
            try
            {
                reservation = await runner.ReserveAsync(model, () => Estimate(request, Tokens.TokenEstimator.ForProviderType(model.ProviderType)), cancellationToken).ConfigureAwait(false);
                var payer = reservation?.Request.Subject ?? capturedPayer;
                var client = providerClient(model);
                var firstAudio = await SynthesizeSingleChunkAsync(model, client, request, chunks[0], progress, hasAlternative: i < eligible.Count - 1, cancellationToken).ConfigureAwait(false);
                chosen = new StreamSession(model, client, chunks, firstAudio, reservation, payer, started, activity, progress);
                handoff = true;
                break;
            }
            catch (LlmException ex)
            {
                var failover = SpeechRunner.CanFailover(ex);
                settled = await runner.FailureAsync(model, ex, progress.Usage, time.GetElapsedTime(started), activity, failover, payer: reservation?.Request.Subject ?? capturedPayer).ConfigureAwait(false);
                if (!failover)
                {
                    throw;
                }

                last = ex;
            }
            catch (OperationCanceledException) when (progress.HasCompletedChunk)
            {
                settled = await runner.InterruptedAsync(model, progress.Usage, time.GetElapsedTime(started), reservation?.Request.Subject ?? capturedPayer).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex) when (progress.HasCompletedChunk)
            {
                settled = await runner.PaidFailureAsync(
                    model, ex, progress.Usage, time.GetElapsedTime(started), activity, reservation?.Request.Subject ?? capturedPayer).ConfigureAwait(false);
                throw;
            }
            finally
            {
                if (!handoff)
                {
                    await runner.SettleAsync(reservation, settled).ConfigureAwait(false);
                    activity?.Dispose();
                }
            }
        }

        if (chosen is null)
        {
            throw last!;
        }

        // Phase 2: the model is locked (one voice): emit the first chunk, synthesize and emit the following ones, settle at the end or on interruption.
        using var chosenActivity = chosen.Activity;
        var chosenModel = chosen.Model;
        var chosenProgress = chosen.Progress;
        var chosenPayer = chosen.Payer;
        var totalDuration = chosen.FirstAudio.Duration;
        decimal chosenSettled = 0;
        var finalized = false;
        LlmUsageRecord? completedRecord = null;
        try
        {
            if (chosen.Chunks.Count == 1)
            {
                // All chunks are already recorded: success is recorded before the last clip is emitted, so leaving the loop after it does not produce a
                // false abandoned record.
                completedRecord = await runner.SuccessAsync(chosenModel, chosenProgress.Usage, (long)totalDuration.TotalMilliseconds, time.GetElapsedTime(chosen.Started), chosenActivity, chosenPayer)
                    .ConfigureAwait(false);
                chosenSettled = completedRecord.Cost ?? 0;
                finalized = true;
            }

            yield return ChunkUpdate(chosenModel, chosen.FirstAudio, chunkIndex: 0, chosen.Chunks.Count);

            for (var chunkIndex = 1; chunkIndex < chosen.Chunks.Count; chunkIndex++)
            {
                Audio chunkAudio;
                var previousActivity = System.Diagnostics.Activity.Current;
                if (chosenActivity is not null)
                {
                    System.Diagnostics.Activity.Current = chosenActivity;
                }

                try
                {
                    // After the first chunk is emitted there is no failover to another model (hasAlternative = false — retries stay with the same voice).
                    chunkAudio = await SynthesizeSingleChunkAsync(chosenModel, chosen.Client, request, chosen.Chunks[chunkIndex], chosenProgress, hasAlternative: false, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (LlmException ex)
                {
                    chosenSettled = await runner.FailureAsync(
                        chosenModel, ex, chosenProgress.Usage, time.GetElapsedTime(chosen.Started), chosenActivity,
                        failover: false, recordHealth: SpeechRunner.CanFailover(ex), payer: chosenPayer).ConfigureAwait(false);
                    finalized = true;
                    throw;
                }
                catch (OperationCanceledException)
                {
                    chosenSettled = await runner.InterruptedAsync(
                        chosenModel, chosenProgress.Usage, time.GetElapsedTime(chosen.Started), chosenPayer).ConfigureAwait(false);
                    finalized = true;
                    throw;
                }
                catch (Exception ex)
                {
                    // Classify faults consistently across the first and all subsequent chunks.
                    chosenSettled = await runner.PaidFailureAsync(
                        chosenModel, ex, chosenProgress.Usage, time.GetElapsedTime(chosen.Started), chosenActivity, chosenPayer).ConfigureAwait(false);
                    finalized = true;
                    throw;
                }
                finally
                {
                    System.Diagnostics.Activity.Current = previousActivity;
                }

                totalDuration += chunkAudio.Duration;
                if (chunkIndex == chosen.Chunks.Count - 1)
                {
                    completedRecord = await runner.SuccessAsync(chosenModel, chosenProgress.Usage, (long)totalDuration.TotalMilliseconds, time.GetElapsedTime(chosen.Started), chosenActivity, chosenPayer)
                        .ConfigureAwait(false);
                    chosenSettled = completedRecord.Cost ?? 0;
                    finalized = true;
                }

                yield return ChunkUpdate(chosenModel, chunkAudio, chunkIndex, chosen.Chunks.Count);
            }

            yield return SummaryUpdate(chosenModel, chosen.Chunks.Count, chosenProgress.Usage, totalDuration, completedRecord!);
        }
        finally
        {
            // Early exit from await foreach (break/return) before the last chunk is recorded: the chunks already recorded are paid for.
            try
            {
                if (!finalized && chosenProgress.HasCompletedChunk)
                {
                    chosenSettled = await runner.InterruptedAsync(
                        chosenModel, chosenProgress.Usage, time.GetElapsedTime(chosen.Started), chosenPayer).ConfigureAwait(false);
                }
            }
            finally
            {
                await runner.SettleAsync(chosen.Reservation, chosenSettled).ConfigureAwait(false);
            }
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is not null ? null
        : serviceType == typeof(TextToSpeechClientMetadata) ? _metadata
        : serviceType == typeof(TextToSpeechTaskRoute) ? route
        : serviceType.IsInstanceOfType(this) ? this
        : null;

    public void Dispose()
    {
    }

    /// <summary>Whether the model can handle the request (format, SSML).</summary>
    private bool Fits(SpeechModelRoute model, Request request, out string reason)
    {
        var caps = capabilities(model);
        if (request.Ssml && !caps.Ssml)
        {
            reason = $"model '{model.ModelAlias}' does not accept SSML";
            return false;
        }

        if (!caps.Formats.Contains(request.Format, StringComparer.OrdinalIgnoreCase))
        {
            reason = $"model '{model.ModelAlias}' does not produce format '{request.Format}'";
            return false;
        }

        reason = "";
        return true;
    }

    private async Task<Audio> SynthesizeAsync(SpeechModelRoute model, Request request, Progress progress, bool hasAlternative, CancellationToken ct)
    {
        var client = providerClient(model);
        var caps = capabilities(model);
        if (request.Turns is null)
        {
            // A single text or SSML: one request, format without conversion (mp3/opus straight from the provider).
            return await SynthesizeSingleChunkAsync(model, client, request, request.Text, progress, hasAlternative, ct).ConfigureAwait(false);
        }

        var voices = request.Turns.Select(t => t.Speaker).Distinct(StringComparer.Ordinal)
            .ToDictionary(s => s, s => route.VoiceFor(request.SpeakerVoice(s), model) ?? s, StringComparer.Ordinal);
        var parts = new List<PcmAudio>();
        var dialog = client.GetService(typeof(IDialogTextToSpeechClient)) as IDialogTextToSpeechClient;
        if (voices.Count >= 2 && dialog is not null && caps.SupportsDialog(voices.Count))
        {
            foreach (var chunk in Chunks(request.Turns, caps))
            {
                parts.Add(await ChunkAsync(model, client, dialog, chunk, voices, request, progress, hasAlternative, ct).ConfigureAwait(false));
            }
        }
        else if (voices.Count == 1)
        {
            // One character: the text of the lines in one request (in parts when the provider has a character limit).
            foreach (var chunk in Chunks(request.Turns, caps with { MaxTurnsPerRequest = null }))
            {
                parts.Add(await TurnAsync(model, client, chunk, voices, request, progress, hasAlternative, ct).ConfigureAwait(false));
            }
        }
        else
        {
            LogPerTurn(logger, route.Task, model.ModelAlias, voices.Count, request.Turns.Count);
            foreach (var turn in request.Turns)
            {
                parts.Add(await TurnAsync(model, client, [turn], voices, request, progress, hasAlternative, ct).ConfigureAwait(false));
            }
        }

        progress.Pauses += request.Pause * (parts.Count - 1);
        return Audio.FromPcm(SpeechAudio.Concat(parts, request.Pause), request.Format);
    }

    private async Task<PcmAudio> ChunkAsync(
        SpeechModelRoute model, ITextToSpeechClient client, IDialogTextToSpeechClient dialog, IReadOnlyList<SpeechTurn> chunk,
        Dictionary<string, string> voices, Request request, Progress progress, bool hasAlternative, CancellationToken ct)
    {
        var speakers = chunk.Select(t => t.Speaker).Distinct(StringComparer.Ordinal).ToList();
        if (speakers.Count < 2 || !capabilities(model).SupportsDialog(speakers.Count))
        {
            // A part with one character (e.g. a longer monologue in the middle of a dialog): Gemini requires exactly two voices.
            return await TurnAsync(model, client, chunk, voices, request, progress, hasAlternative, ct).ConfigureAwait(false);
        }

        var options = request.Options(model, route, voice: null, "pcm");
        options.SpeakerVoices = speakers.ToDictionary(s => s, s => voices[s], StringComparer.Ordinal);
        var response = await runner.WithRetriesAsync(c => dialog.GetDialogAudioAsync(chunk, options, c), hasAlternative, ct, progress.Add).ConfigureAwait(false);
        progress.Add(response.Usage);
        var data = response.GetAudio();
        return SpeechAudio.ToPcm(data.Data.Span, data.MediaType);
    }

    /// <summary>
    /// Lines of one character: consecutive lines in the same language go in one request (texts joined with a new line), and a change of
    /// language starts a new request, because the provider accepts one language per request.
    /// </summary>
    private async Task<PcmAudio> TurnAsync(
        SpeechModelRoute model, ITextToSpeechClient client, IReadOnlyList<SpeechTurn> turns, Dictionary<string, string> voices,
        Request request, Progress progress, bool hasAlternative, CancellationToken ct)
    {
        var parts = new List<PcmAudio>();
        for (var start = 0; start < turns.Count;)
        {
            var options = request.Options(model, route, voices[turns[start].Speaker], "pcm");
            var taskLanguage = options.Language;
            string? LanguageOf(SpeechTurn turn) => string.IsNullOrWhiteSpace(turn.Language) ? taskLanguage : turn.Language;
            options.Language = LanguageOf(turns[start]);
            var group = turns.Skip(start).TakeWhile(t => string.Equals(LanguageOf(t), options.Language, StringComparison.OrdinalIgnoreCase)).ToList();
            start += group.Count;

            var text = string.Join("\n", group.Select(t => t.Text.Trim()));
            var response = await runner.WithRetriesAsync(c => client.GetAudioAsync(text, options, c), hasAlternative, ct, progress.Add).ConfigureAwait(false);
            progress.Add(response.Usage);
            var data = response.GetAudio();
            parts.Add(SpeechAudio.ToPcm(data.Data.Span, data.MediaType));
        }

        progress.Pauses += request.Pause * (parts.Count - 1);
        return parts.Count == 1 ? parts[0] : SpeechAudio.Concat(parts, request.Pause);
    }

    /// <summary>Lines divided into requests according to the provider's limits (number of lines, characters); a line is never split.</summary>
    internal static List<List<SpeechTurn>> Chunks(IReadOnlyList<SpeechTurn> turns, SpeechCapabilities caps)
    {
        var chunks = new List<List<SpeechTurn>>();
        var current = new List<SpeechTurn>();
        var chars = 0;
        foreach (var turn in turns)
        {
            if (current.Count > 0
                && ((caps.MaxTurnsPerRequest is int maxTurns && current.Count >= maxTurns)
                    || (caps.MaxCharactersPerRequest is int maxChars && chars + turn.Text.Length > maxChars)))
            {
                chunks.Add(current);
                current = [];
                chars = 0;
            }

            current.Add(turn);
            chars += turn.Text.Length;
        }

        if (current.Count > 0)
        {
            chunks.Add(current);
        }

        return chunks;
    }

    /// <summary>
    /// Estimate for the budget: text characters, text tokens (the counter of the provider's family) and audio tokens (about 25 per second, about
    /// 14 characters per second of speech).
    /// </summary>
    private static UsageDetails Estimate(Request request, Tokens.TokenEstimator tokens)
    {
        var chars = request.Turns?.Sum(t => (long)t.Text.Length) ?? request.Text.Length;
        var textTokens = request.Turns?.Sum(t => tokens.EstimateText(t.Text)) ?? tokens.EstimateText(request.Text);
        return new UsageDetails
        {
            InputTokenCount = textTokens,
            InputTextTokenCount = textTokens,
            OutputTokenCount = chars * 2,
            OutputAudioTokenCount = chars * 2,
            AdditionalCounts = new() { [ZiarnoKeys.Characters] = chars },
        };
    }

    private static TextToSpeechResponse Response(SpeechModelRoute model, Audio audio, UsageDetails? usage, LlmUsageRecord record)
    {
        var response = new TextToSpeechResponse([new DataContent(audio.Data, audio.MediaType)])
        {
            ModelId = model.ModelId,
            Usage = usage,
            AdditionalProperties = new()
            {
                [ZiarnoKeys.Model] = model.ModelAlias,
                [ZiarnoKeys.Provider] = model.Provider,
            },
        };
        if (record.Cost is { } cost)
        {
            response.AdditionalProperties[ZiarnoKeys.Cost] = cost;
            response.AdditionalProperties[ZiarnoKeys.Currency] = record.Currency;
        }

        if (audio.Duration > TimeSpan.Zero)
        {
            response.AdditionalProperties[ZiarnoKeys.AudioDurationMs] = (long)audio.Duration.TotalMilliseconds;
        }

        return response;
    }

    private async Task<Audio> SynthesizeSingleChunkAsync(
        SpeechModelRoute model, ITextToSpeechClient client, Request request, string chunkText, Progress progress, bool hasAlternative, CancellationToken ct)
    {
        var single = request.Options(model, route, route.VoiceFor(request.Voice, model), request.Format);
        var response = await runner.WithRetriesAsync(c => client.GetAudioAsync(chunkText, single, c), hasAlternative, ct, progress.Add).ConfigureAwait(false);
        progress.Add(response.Usage);
        var data = response.GetAudio();
        if (request.Format is "mp3" or "opus")
        {
            return new Audio(data.Data.ToArray(), data.MediaType, TimeSpan.Zero);
        }

        var pcm = SpeechAudio.ToPcm(data.Data.Span, data.MediaType);
        return Audio.FromPcm(pcm, request.Format);
    }

    private static IReadOnlyList<string> SplitForStreaming(Request request, SpeechCapabilities caps)
    {
        var firstMax = request.FirstChunkMaxChars ?? SpeechText.DefaultFirstChunkMaxChars;
        var subsequentMax = request.SubsequentChunkMaxChars ?? SpeechText.DefaultSubsequentChunkMaxChars;
        if (caps.MaxCharactersPerRequest is int maxChars && maxChars > 0)
        {
            firstMax = Math.Min(firstMax, maxChars);
            subsequentMax = Math.Min(subsequentMax, maxChars);
        }

        return SpeechText.SplitSentences(request.Text, firstMax, subsequentMax);
    }

    private static TextToSpeechResponseUpdate ChunkUpdate(SpeechModelRoute model, Audio audio, int chunkIndex, int chunkCount)
    {
        var props = new AdditionalPropertiesDictionary
        {
            [ZiarnoKeys.Model] = model.ModelAlias,
            [ZiarnoKeys.Provider] = model.Provider,
            [ZiarnoKeys.SpeechChunkIndex] = chunkIndex,
            [ZiarnoKeys.SpeechChunkCount] = chunkCount,
        };
        if (audio.Duration > TimeSpan.Zero)
        {
            props[ZiarnoKeys.AudioDurationMs] = (long)audio.Duration.TotalMilliseconds;
        }

        return new TextToSpeechResponseUpdate([new DataContent(audio.Data, audio.MediaType)])
        {
            Kind = TextToSpeechResponseUpdateKind.AudioUpdating,
            ModelId = model.ModelId,
            AdditionalProperties = props,
        };
    }

    private static TextToSpeechResponseUpdate SummaryUpdate(
        SpeechModelRoute model, int chunkCount, UsageDetails? usage, TimeSpan totalDuration, LlmUsageRecord record)
    {
        var props = new AdditionalPropertiesDictionary
        {
            [ZiarnoKeys.Model] = model.ModelAlias,
            [ZiarnoKeys.Provider] = model.Provider,
            [ZiarnoKeys.SpeechChunkCount] = chunkCount,
        };
        if (record.Cost is { } cost)
        {
            props[ZiarnoKeys.Cost] = cost;
            props[ZiarnoKeys.Currency] = record.Currency;
        }

        if (totalDuration > TimeSpan.Zero)
        {
            props[ZiarnoKeys.AudioDurationMs] = (long)totalDuration.TotalMilliseconds;
        }

        List<AIContent> contents = usage is not null ? [new UsageContent(usage)] : [];
        return new TextToSpeechResponseUpdate(contents)
        {
            Kind = TextToSpeechResponseUpdateKind.AudioUpdated,
            ModelId = model.ModelId,
            AdditionalProperties = props,
        };
    }

    private sealed record StreamSession(
        SpeechModelRoute Model,
        ITextToSpeechClient Client,
        IReadOnlyList<string> Chunks,
        Audio FirstAudio,
        Budgets.BudgetReservation? Reservation,
        Budgets.BudgetSubject? Payer,
        long Started,
        System.Diagnostics.Activity? Activity,
        Progress Progress);

    /// <summary>Usage collected from consecutive requests to one model (also on an error in the middle of a dialog).</summary>
    private sealed class Progress
    {
        public bool HasCompletedChunk { get; private set; }

        public UsageDetails? Usage { get; private set; }

        /// <summary>Silence added between the lines of a dialog; lines sent in one request get none.</summary>
        public TimeSpan Pauses { get; set; }

        public void Add(UsageDetails? usage)
        {
            HasCompletedChunk = true;
            if (usage is not null)
            {
                Usage = SpeechRunner.Sum(Usage, usage);
            }
        }
    }

    private sealed record Audio(byte[] Data, string MediaType, TimeSpan Duration)
    {
        public static Audio FromPcm(PcmAudio pcm, string format) => format == "pcm"
            ? new Audio(pcm.Data, SpeechAudio.PcmMediaType(pcm.SampleRate), pcm.Duration)
            : new Audio(SpeechAudio.ToWav(pcm), "audio/wav", pcm.Duration);
    }

    /// <summary>The request after options from code are merged with the task.</summary>
    private sealed record Request(
        string Text,
        IReadOnlyList<SpeechTurn>? Turns,
        string? Voice,
        IReadOnlyDictionary<string, string>? SpeakerVoices,
        bool Ssml,
        string Format,
        string? Language,
        string? Instructions,
        double? Speed,
        TimeSpan Pause,
        TextToSpeechOptions? Code,
        int? FirstChunkMaxChars,
        int? SubsequentChunkMaxChars)
    {
        public static Request From(TextToSpeechTaskRoute route, string text, TextToSpeechOptions? options)
        {
            var z = options as ZiarnoTextToSpeechOptions;
            if (z?.FirstChunkMaxChars is <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(options), z.FirstChunkMaxChars, "Ziarno: FirstChunkMaxChars must be positive.");
            }

            if (z?.SubsequentChunkMaxChars is <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(options), z.SubsequentChunkMaxChars, "Ziarno: SubsequentChunkMaxChars must be positive.");
            }

            if (z?.Ssml == true && z.Turns is not null)
            {
                throw new ArgumentException("Ziarno: use either SSML or lines (Turns), not both.", nameof(options));
            }

            if (z?.Ssml == true && z.StripMarkdown)
            {
                throw new ArgumentException("Ziarno: StripMarkdown does not apply to an SSML document.", nameof(options));
            }

            if (z?.Ssml == true && z.StreamBySentence)
            {
                throw new ArgumentException("Ziarno: StreamBySentence does not support an SSML document.", nameof(options));
            }

            if (z?.Turns is not null && z.StreamBySentence)
            {
                throw new ArgumentException("Ziarno: StreamBySentence applies to a single text, not to a dialog (Turns).", nameof(options));
            }

            var stripMarkdown = z?.StripMarkdown == true;
            var turns = z?.Turns?
                .Select(t => stripMarkdown ? t with { Text = SpeechText.ToSpeakable(t.Text) } : t)
                .Where(t => !string.IsNullOrWhiteSpace(t.Text))
                .ToList();
            if (z?.Turns is not null && (turns is null || turns.Count == 0))
            {
                throw new ArgumentException("Ziarno: the dialog has no lines to record.", nameof(options));
            }

            var effectiveText = turns is null && stripMarkdown ? SpeechText.ToSpeakable(text) : text;
            if (turns is null && string.IsNullOrWhiteSpace(effectiveText))
            {
                throw new ArgumentException("Ziarno: there is no text to synthesize.", nameof(text));
            }

            if (turns is not null && turns.Any(t => string.IsNullOrWhiteSpace(t.Speaker)))
            {
                throw new ArgumentException("Ziarno: a line has no character (Speaker).", nameof(options));
            }

            var format = SpeechCatalog.NormalizeFormat(options?.AudioFormat) ?? route.Format;
            if (format is not ("wav" or "pcm" or "mp3" or "opus"))
            {
                throw new ArgumentException($"Ziarno: unknown recording format '{options?.AudioFormat}' (wav, pcm, mp3, opus).", nameof(options));
            }

            if (turns is not null && format is "mp3" or "opus")
            {
                throw new ArgumentException(
                    $"Ziarno: a dialog can be concatenated losslessly only in WAV or PCM — format '{format}' is only for a single text.", nameof(options));
            }

            var instructions = string.Join("\n\n", new[] { route.Settings.Instructions, z?.Instructions }.Where(s => !string.IsNullOrWhiteSpace(s)));
            return new Request(
                effectiveText,
                turns,
                options?.VoiceId ?? route.Settings.Voice,
                z?.SpeakerVoices,
                z?.Ssml ?? false,
                format,
                options?.Language ?? route.Settings.Language,
                instructions.Length == 0 ? null : instructions,
                options?.Speed is float speed ? speed : route.Settings.Speed,
                z?.PauseMs is int pause ? TimeSpan.FromMilliseconds(Math.Clamp(pause, 0, 10_000)) : route.Pause,
                options,
                z?.FirstChunkMaxChars,
                z?.SubsequentChunkMaxChars);
        }

        /// <summary>Character → voice from code, or without an entry the character itself (a key of the task's cast).</summary>
        public string SpeakerVoice(string speaker) =>
            SpeakerVoices is not null && SpeakerVoices.TryGetValue(speaker, out var voice) && !string.IsNullOrWhiteSpace(voice) ? voice : speaker;

        /// <summary>Options for the provider: model, provider voice, format, language, style and tempo.</summary>
        public ZiarnoTextToSpeechOptions Options(SpeechModelRoute model, TextToSpeechTaskRoute route, string? voice, string format) => new()
        {
            ModelId = model.ModelId,
            VoiceId = voice,
            AudioFormat = format,
            Language = Language,
            Instructions = Instructions,
            Speed = Speed is double s ? (float)s : null,
            Pitch = Code?.Pitch,
            Volume = Code?.Volume,
            Ssml = Ssml,
            AdditionalProperties = Code?.AdditionalProperties?.Clone(),
            RawRepresentationFactory = Code?.RawRepresentationFactory,
        };
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "{Task}: {Model} does not record a dialog of {Speakers} characters in one request — {Turns} lines separately, concatenated losslessly")]
    private static partial void LogPerTurn(ILogger logger, string task, string model, int speakers, int turns);
}
