using System.Diagnostics;
using Microsoft.Extensions.AI;
using Ziarno.Budgets;

namespace Ziarno;

/// <summary>Result of a live check of one task, embedding model or decision model.</summary>
/// <param name="Kind">
/// "task", "embeddings", "decisions", "model" (a chat model without provider credentials), "voice" (a realtime task), "synthesis",
/// "transcription", "image" (an image task), "video" (a video task), "moderation" or "compliance".
/// </param>
/// <param name="Name">Name from the configuration.</param>
/// <param name="Ok">Whether it answered correctly.</param>
/// <param name="AnsweredBy">The model that answered (the fallback after a failover: the configuration works, but the primary model does not).</param>
/// <param name="Duration">Duration of the check.</param>
/// <param name="Cost">Cost of the check (null: a model without pricing).</param>
/// <param name="Error">Kind and shortened text of the error.</param>
public sealed record ModelCheck(string Kind, string Name, bool Ok, string? AnsweredBy, TimeSpan Duration, decimal? Cost, string? Error);

/// <summary>
/// Live configuration check: every task gets a short question and every embedding model one word, after an application is deployed or
/// from a button in an admin panel. It immediately shows a wrong key, a missing deployment, disabled billing or a task that is answered
/// only by a fallback model. The cost is a fraction of a cent per task (payer <c>ziarno-check</c>, so usage records keep it separate from
/// tenants).
/// </summary>
public static class ZiarnoChecks
{
    /// <summary>Payer of the checks (a budget with <c>RequireSubject</c> needs one; a separate entry in usage records).</summary>
    public static readonly BudgetSubject Payer = new("ziarno-check");

    private static string Prompt => (ZiarnoTexts.Polish
        ? "Sprawdzenie połączenia. Odpowiedz jednym słowem: OK."
        : "Connection check. Answer with one word: OK.");

    /// <summary>Beginnings of violation paths that end with a task name (<c>ZiarnoCompliance.Violations</c>); the others (embeddings) concern every check.</summary>
    private static readonly string[] TaskPaths =
        ["Tasks:", "Realtime:Tasks:", "Images:Tasks:", "Video:Tasks:", "Speech:TextToSpeech:", "Speech:SpeechToText:"];

    /// <summary>Default limit of a single check.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Margin above the task's own limit: after the primary model exceeds its limit, the fallback still has time to answer.</summary>
    public static readonly TimeSpan TaskLimitMargin = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Checks tasks (by default all from the configuration) and embedding models, 4 at a time. Models and embeddings of a provider without
    /// credentials (<see cref="ModelState.NotConfigured"/>) are reported as not working, with the missing credentials as the reason and
    /// without a call (chat models as "model"); a task with such a primary model answers with a fallback model
    /// (<see cref="ModelCheck.AnsweredBy"/>). Timeout of a task check (<see cref="TaskCheckTimeout"/>): <c>Tasks:{t}:CheckTimeoutSeconds</c>, then
    /// <paramref name="timeout"/>, and without them 60 s or the task's own limit + 15 s when that is longer (document reading: 180 s).
    /// Embeddings: <paramref name="timeout"/> or 60 s. In relaxed compliance mode with violations, a "compliance" entry is added at the end
    /// (<see cref="ModelCheck.Ok"/> = false, without a call) with the list of violations: a configuration that will not start in production.
    /// <para>
    /// Voice and speech tasks are checked too, each with the cheapest possible call. "voice": a realtime session is established
    /// (configuration confirmed by the provider) and closed without a response and without audio (USD 0: OpenAI and Gemini count tokens only
    /// in a response). "synthesis": <see cref="SpeechCheckText"/> (12 characters) and a check that audio came back (Azure HD about
    /// USD 0.0003, gpt-4o-mini-tts about USD 0.0005). "transcription": the embedded recording "Dzień dobry." (1.25 s, WAV 16 kHz)
    /// and a check that the transcript contains it (gpt-transcribe about USD 0.0001, local Whisper 0). Timeout: the task's
    /// <c>CheckTimeoutSeconds</c> → <paramref name="timeout"/> → 60 s or the task's own limit + 15 s when longer
    /// (<see cref="SpeechCheckTimeout"/>, <see cref="RealtimeCheckTimeout"/>). The <paramref name="tasks"/> list selects tasks
    /// by name across all kinds.
    /// </para>
    /// <para>
    /// Image tasks ("image") are checked without generating anything: OpenAI and Azure OpenAI with <c>POST /images/generations</c>
    /// and <c>n: 0</c> (refused after the key and the model or deployment are verified), Vertex and the Gemini API with <c>countTokens</c> on
    /// the image model (Vertex also detects disabled billing); USD 0. For a provider without a free check, one low-quality image is
    /// generated on the task's model (gpt-image-2 low about USD 0.006; OpenAI shuts down gpt-image-1-mini on December 1, 2026). Limit:
    /// <see cref="ImageCheckTimeout"/>.
    /// </para>
    /// </summary>
    public static async Task<IReadOnlyList<ModelCheck>> CheckAsync(
        this IZiarno ai, IEnumerable<string>? tasks = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ai);
        var limit = timeout ?? DefaultTimeout;
        var checks = new List<Func<Task<ModelCheck>>>();
        const string prefix = "embeddings:";
        var statuses = ai.ModelStatuses();
        var notConfigured = statuses.Where(s => s.State == ModelState.NotConfigured).ToDictionary(s => s.Model, StringComparer.OrdinalIgnoreCase);
        var taskNames = (tasks ?? ai.Tasks).ToList();

        // Models without credentials from the routes of the checked tasks: each once, before the tasks (an unknown task is reported by its own check).
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in taskNames.Where(t => ai.Tasks.Contains(t, StringComparer.OrdinalIgnoreCase)).SelectMany(t => ai.Route(t).Candidates))
        {
            if (notConfigured.TryGetValue(candidate.ModelAlias, out var status) && reported.Add(candidate.ModelAlias))
            {
                checks.Add(() => Task.FromResult(NotConfigured("model", status.Model, status)));
            }
        }

        foreach (var task in tasks is null ? taskNames : taskNames.Where(t => ai.Tasks.Contains(t, StringComparer.OrdinalIgnoreCase) || !IsVoiceTask(ai, t)))
        {
            var taskLimit = ai.Tasks.Contains(task, StringComparer.OrdinalIgnoreCase) ? TaskCheckTimeout(ai.Route(task), timeout) : limit;
            checks.Add(() => RunAsync("task", task, taskLimit, async ct =>
            {
                var response = await ai.Chat(task).GetResponseAsync([new ChatMessage(ChatRole.User, Prompt)], cancellationToken: ct).ConfigureAwait(false);
                return (response.GetModelAlias(), response.GetCost(), string.IsNullOrWhiteSpace(response.Text) ? "empty response" : null);
            }, cancellationToken));
        }

        foreach (var name in statuses.Select(s => s.Model).Where(m => m.StartsWith(prefix, StringComparison.Ordinal)).Select(m => m[prefix.Length..]))
        {
            if (notConfigured.TryGetValue(prefix + name, out var missing))
            {
                checks.Add(() => Task.FromResult(NotConfigured("embeddings", name, missing)));
                continue;
            }

            checks.Add(() => RunAsync("embeddings", name, limit, async ct =>
            {
                using var scope = UsageScope.Begin();
                var vectors = await ai.Embeddings(name).GenerateAsync(["check"], cancellationToken: ct).ConfigureAwait(false);
                return (name, CostOf(scope), vectors.Count == 1 && vectors[0].Vector.Length > 0 ? null : "empty vector");
            }, cancellationToken));
        }

        AddVoiceChecks(ai, tasks is null ? null : taskNames, timeout, checks, cancellationToken);
        AddImageChecks(ai, tasks is null ? null : taskNames, timeout, checks, cancellationToken);
        AddVideoChecks(ai, tasks is null ? null : taskNames, timeout, checks, cancellationToken);
        var results = await InBatchesAsync(checks, 4).ConfigureAwait(false);
        return Compliance(ai, tasks is null ? null : taskNames) is { } compliance ? [.. results, compliance] : results;
    }

    /// <summary>Text of the synthesis check: short (cost is counted in characters), but an ordinary sentence that every provider will read.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    public const string SpeechCheckText = "Checking now.";

    /// <summary>
    /// Whether the name belongs to voice, speech, image or video tasks (the task list in <c>CheckAsync</c> selects by name across all kinds).
    /// </summary>
    private static bool IsVoiceTask(IZiarno ai, string name) =>
        ai.RealtimeTasks.Contains(name, StringComparer.OrdinalIgnoreCase)
        || ai.TextToSpeechTasks.Contains(name, StringComparer.OrdinalIgnoreCase)
        || ai.SpeechToTextTasks.Contains(name, StringComparer.OrdinalIgnoreCase)
        || ai.ImageTasks.Contains(name, StringComparer.OrdinalIgnoreCase)
        || ai.VideoTasks.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Checks of image tasks, by the cheapest way that proves the route: the provider's free check (OpenAI and Azure OpenAI:
    /// <c>POST /images/generations</c> with <c>n: 0</c>, rejected after the key and the model/deployment are verified; Vertex and the Gemini
    /// API: <c>countTokens</c> on the image model), and for a provider without such a check, one low-quality image.
    /// </summary>
    private static void AddImageChecks(IZiarno ai, List<string>? names, TimeSpan? timeout, List<Func<Task<ModelCheck>>> checks, CancellationToken cancellationToken)
    {
#pragma warning disable MEAI001 // images are experimental in MEAI; Ziarno marks its own API the same way
        foreach (var task in ai.ImageTasks.Where(t => names is null || names.Contains(t, StringComparer.OrdinalIgnoreCase)))
        {
            checks.Add(() => RunAsync("image", task, Limit(() => ImageCheckTimeout(ai.ImagesRoute(task), timeout), timeout), async ct =>
            {
                var generator = ai.Images(task);
                if (generator.GetService(typeof(Images.ZiarnoImageGenerator)) is Images.ZiarnoImageGenerator ziarno)
                {
                    return await ziarno.CheckAsync(ct).ConfigureAwait(false);
                }

                // Another IZiarno implementation, without access to provider checks: one low-quality image.
                var response = await generator.GenerateAsync(new ImageGenerationRequest(Images.ZiarnoImageGenerator.CheckPrompt),
                    new ZiarnoImageGenerationOptions { Count = 1, Quality = "low" }, ct).ConfigureAwait(false);
                return (response.GetModelAlias(), response.GetCost(), response.Contents.OfType<DataContent>().Any() ? null : "no image in the response");
            }, cancellationToken));
        }
#pragma warning restore MEAI001
    }

    /// <summary>
    /// Timeout of an image task check: the task's <c>CheckTimeoutSeconds</c> → <paramref name="timeout"/> → 60 s or
    /// (request limit × number of models) + 15 s when longer, as for speech tasks.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    public static TimeSpan ImageCheckTimeout(ImageTaskRoute route, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(route);
        return SpeechCheckTimeout(route.Settings.CheckTimeoutSeconds, route.Settings.TimeoutSeconds, route.Candidates.Count, timeout);
    }

    /// <summary>Timeout of a video task check: the task's <c>CheckTimeoutSeconds</c> → <paramref name="timeout"/> → 60 s.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Video)]
    public static TimeSpan VideoCheckTimeout(VideoTaskRoute route, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(route);
        if (route.Settings.CheckTimeoutSeconds is int explicitSeconds and > 0)
        {
            return TimeSpan.FromSeconds(explicitSeconds);
        }

        return timeout ?? DefaultTimeout;
    }

    private static void AddVideoChecks(IZiarno ai, List<string>? names, TimeSpan? timeout, List<Func<Task<ModelCheck>>> checks, CancellationToken cancellationToken)
    {
        foreach (var task in ai.VideoTasks.Where(t => names is null || names.Contains(t, StringComparer.OrdinalIgnoreCase)))
        {
            checks.Add(() => RunAsync("video", task, Limit(() => VideoCheckTimeout(ai.VideoRoute(task), timeout), timeout), async ct =>
            {
                var generator = ai.Video(task);
                if (generator.GetService(typeof(Video.ZiarnoVideoGenerator)) is Video.ZiarnoVideoGenerator ziarno)
                {
                    return await ziarno.CheckAsync(ct).ConfigureAwait(false);
                }

                return (ai.VideoRoute(task).Primary.ModelAlias, 0m, null);
            }, cancellationToken));
        }
    }

    /// <summary>Checks of voice, synthesis and transcription tasks; <paramref name="names"/> null means all.</summary>
    private static void AddVoiceChecks(IZiarno ai, List<string>? names, TimeSpan? timeout, List<Func<Task<ModelCheck>>> checks, CancellationToken cancellationToken)
    {
        bool Selected(string task) => names is null || names.Contains(task, StringComparer.OrdinalIgnoreCase);
#pragma warning disable MEAI001 // voice and speech are experimental in MEAI; Ziarno marks its own API the same way
        foreach (var task in ai.RealtimeTasks.Where(Selected))
        {
            checks.Add(() => RunAsync("voice", task, Limit(() => RealtimeCheckTimeout(ai.RealtimeRoute(task), timeout), timeout), async ct =>
            {
                // An established session means the provider confirmed the configuration (OpenAI session.updated, Gemini setupComplete); without a
                // response and without audio nothing is charged.
                await using var session = await ai.Realtime(task).CreateSessionAsync(cancellationToken: ct).ConfigureAwait(false);
                var info = session.GetService<RealtimeSessionInfo>();
                return (info?.Model, info?.Cost, null);
            }, cancellationToken));
        }

        foreach (var task in ai.TextToSpeechTasks.Where(Selected))
        {
            checks.Add(() => RunAsync("synthesis", task, Limit(() =>
            {
                var route = ai.TextToSpeechRoute(task);
                return SpeechCheckTimeout(route.Settings.CheckTimeoutSeconds, route.Settings.TimeoutSeconds, route.Candidates.Count, timeout);
            }, timeout), async ct =>
            {
                using var scope = UsageScope.Begin();

                // The voice as in real synthesis: the task's default or a character from the cast, mapped to the voice of the checked model.
                // Otherwise a task that has only a cast would fail because Azure Speech gets no voice for the text.
                var voice = ai.TextToSpeechRoute(task).DefaultVoice;
                var response = await ai.TextToSpeech(task)
                    .GetAudioAsync(SpeechCheckText, voice is null ? null : new TextToSpeechOptions { VoiceId = voice }, ct).ConfigureAwait(false);
                var audio = response.Contents.OfType<DataContent>().Sum(d => d.Data.Length);
                return (Property(response.AdditionalProperties, ZiarnoKeys.Model), response.AdditionalProperties?.TryGetValue(ZiarnoKeys.Cost, out var c) == true && c is decimal d ? d : CostOf(scope),
                    audio > 44 ? null : $"no audio in the response ({audio} B)");
            }, cancellationToken));
        }

        foreach (var task in ai.SpeechToTextTasks.Where(Selected))
        {
            checks.Add(() => RunAsync("transcription", task, Limit(() =>
            {
                var route = ai.SpeechToTextRoute(task);
                return SpeechCheckTimeout(route.Settings.CheckTimeoutSeconds, route.Settings.TimeoutSeconds, route.Candidates.Count, timeout);
            }, timeout), async ct =>
            {
                using var scope = UsageScope.Begin();
                var response = await ai.SpeechToText(task).GetTextAsync(new DataContent(CheckRecording(), "audio/wav"), cancellationToken: ct).ConfigureAwait(false);
                var text = response.Text ?? "";
                return (Property(response.AdditionalProperties, ZiarnoKeys.Model), response.AdditionalProperties?.TryGetValue(ZiarnoKeys.Cost, out var c) == true && c is decimal d ? d : CostOf(scope),
                    text.Contains("dobr", StringComparison.OrdinalIgnoreCase) ? null
                        : text.Length == 0 ? "empty transcript" : Shorten($"the recording 'Dzień dobry.' was transcribed as '{text}'"));
            }, cancellationToken));
        }
#pragma warning restore MEAI001
    }

    /// <summary>
    /// Timeout of a speech task check: the task's <c>CheckTimeoutSeconds</c> → <paramref name="timeout"/> from the call →
    /// 60 s or (the task's own request limit × number of models) + 15 s when longer, which leaves time for the fallback after the primary times out.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    public static TimeSpan SpeechCheckTimeout(int? checkTimeoutSeconds, int? timeoutSeconds, int models, TimeSpan? timeout = null)
    {
        if (checkTimeoutSeconds is int explicitSeconds and > 0)
        {
            return TimeSpan.FromSeconds(explicitSeconds);
        }

        if (timeout is { } fromCall)
        {
            return fromCall;
        }

        var derived = TimeSpan.FromSeconds((timeoutSeconds ?? 0) * (double)Math.Max(models, 1)) + TaskLimitMargin;
        return timeoutSeconds is > 0 && derived > DefaultTimeout ? AtMostTimer(derived) : DefaultTimeout;
    }

    /// <summary>
    /// Timeout of a voice task check: the task's <c>CheckTimeoutSeconds</c> → <paramref name="timeout"/> → 60 s or
    /// <c>Realtime:ConnectTimeoutSeconds</c> × number of models + 15 s when longer (failover while connecting tries the models in turn).
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    public static TimeSpan RealtimeCheckTimeout(RealtimeTaskRoute route, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(route);
        return SpeechCheckTimeout(route.Settings.CheckTimeoutSeconds, route.ConnectTimeoutSeconds, route.Candidates.Count, timeout);
    }

    /// <summary>Check limit from the route; on a route error (reported by the check itself, not by an exception from CheckAsync), the limit from the call or 60 s.</summary>
    private static TimeSpan Limit(Func<TimeSpan> compute, TimeSpan? timeout)
    {
        try
        {
            return compute();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or KeyNotFoundException)
        {
            return timeout ?? DefaultTimeout;
        }
    }

    private static string? Property(AdditionalPropertiesDictionary? properties, string key) =>
        properties?.TryGetValue(key, out var value) == true ? value as string : null;

    /// <summary>
    /// Recording for the transcription check: "Dzień dobry." (Julo, public domain), WAV PCM16 mono 16 kHz, 1.25 s. It is embedded in the
    /// package because the check runs in production without test files.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    public static byte[] CheckRecording()
    {
        using var stream = typeof(ZiarnoChecks).Assembly.GetManifestResourceStream("ziarno-check-dzien-dobry.wav")
            ?? throw new InvalidOperationException("Ziarno: the embedded recording ziarno-check-dzien-dobry.wav is missing.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    /// <summary>
    /// Timeout of a task check: <see cref="TaskRoute.CheckTimeoutSeconds"/> (explicit for this task), then
    /// <paramref name="timeout"/> from the call, and without them <see cref="DefaultTimeout"/> or, when the task has a longer limit of its own
    /// (<see cref="TaskRoute.TimeoutSeconds"/>, <see cref="TaskRoute.RoundTimeoutSeconds"/>), that limit + <see cref="TaskLimitMargin"/>.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    public static TimeSpan TaskCheckTimeout(TaskRoute route, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(route);
        if (route.CheckTimeoutSeconds is int explicitSeconds and > 0)   // ≤ 0 stops startup; in a manually built route it is treated as not set
        {
            return TimeSpan.FromSeconds(explicitSeconds);
        }

        if (timeout is { } fromCall)
        {
            return fromCall;
        }

        var own = Math.Max(route.TimeoutSeconds ?? 0, route.RoundTimeoutSeconds ?? 0);
        var derived = TimeSpan.FromSeconds(own) + TaskLimitMargin;
        return own > 0 && derived > DefaultTimeout ? AtMostTimer(derived) : DefaultTimeout;
    }

    /// <summary>A computed limit above the longest timer (about 49 days) would throw instead of limiting the check.</summary>
    private static TimeSpan AtMostTimer(TimeSpan derived) => derived < Pipeline.TimerLimits.Max ? derived : Pipeline.TimerLimits.Max;

    /// <summary>The "compliance" entry for violations tolerated in relaxed mode; with a task list, only the violations of those tasks and embeddings.</summary>
    private static ModelCheck? Compliance(IZiarno ai, List<string>? tasks)
    {
        var report = ai.Compliance;
        var violations = tasks is null
            ? report.Violations
            : [.. report.Violations.Where(v => TaskPaths.FirstOrDefault(p => v.Path.StartsWith(p, StringComparison.Ordinal)) is not { } prefix
                || tasks.Contains(v.Path[prefix.Length..], StringComparer.OrdinalIgnoreCase))];
        if (violations.Count == 0)
        {
            return null;
        }

        var scoped = report with { Violations = violations };
        var detail = string.Join("; ", violations.Select(v => $"{v.Path} → {v.Model}"));
        return new ModelCheck("compliance", report.Mode == ComplianceMode.Relaxed ? "relaxed" : "strict", false, null, TimeSpan.Zero, null,
            Shorten($"{scoped.Summary}; in production (strict mode) startup will fail: {detail}", 600));
    }

    /// <summary>
    /// One check with a timeout and the payer <see cref="Payer"/>: a provider error, a configuration error or no answer in time
    /// gives a "not working" result with a description, never an exception (for decision models and the application's own checks).
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    public static async Task<ModelCheck> RunAsync(
        string kind, string name, TimeSpan timeout, Func<CancellationToken, Task<(string? AnsweredBy, decimal? Cost, string? Problem)>> check,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(check);
        using var payer = LlmBudget.For(Payer);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        var watch = Stopwatch.StartNew();
        try
        {
            var (answeredBy, cost, problem) = await check(limit.Token).ConfigureAwait(false);
            return new ModelCheck(kind, name, problem is null, answeredBy, watch.Elapsed, cost, problem);
        }
        catch (LlmException ex)
        {
            return new ModelCheck(kind, name, false, null, watch.Elapsed, null, $"{ex.Kind}: {Shorten(ex.Message)}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ModelCheck(kind, name, false, null, watch.Elapsed, null, $"no response within {timeout.TotalSeconds:0} s");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or HttpRequestException or NotSupportedException or FormatException)
        {
            return new ModelCheck(kind, name, false, null, watch.Elapsed, null, Shorten(ex.Message));
        }
    }

    private static async Task<IReadOnlyList<ModelCheck>> InBatchesAsync(List<Func<Task<ModelCheck>>> checks, int parallel)
    {
        var results = new ModelCheck[checks.Count];
        using var gate = new SemaphoreSlim(parallel);
        await Task.WhenAll(checks.Select(async (check, i) =>
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                results[i] = await check().ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);
        return results;
    }

    /// <summary>Cost of the calls in the scope; null when no record had pricing.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    public static decimal? CostOf(UsageScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return scope.Records.Any(r => r.Cost is not null) ? scope.TotalCost : null;
    }

    private static ModelCheck NotConfigured(string kind, string name, ModelStatus status) =>
        new(kind, name, false, null, TimeSpan.Zero, null, Shorten(status.LastError ?? "missing provider credentials"));

    private static string Shorten(string text, int max = 200) => text.Length <= max ? text : text[..max] + "…";
}
