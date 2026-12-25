using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.AI;
using Ziarno.Pipeline;

namespace Ziarno;

/// <summary>Voice session model after configuration is merged: provider identifier, pricing and the matched transcription model.</summary>
/// <param name="ModelAlias">Alias from <c>Ziarno:Models</c>.</param>
/// <param name="Provider">Provider name from configuration.</param>
/// <param name="ProviderType">Provider type.</param>
/// <param name="ModelId">Identifier at the provider (deployment).</param>
/// <param name="Pricing">Model pricing (with audio prices).</param>
/// <param name="TranscriptionAlias">Alias of the transcription model of the same provider (null — no transcription from configuration).</param>
/// <param name="TranscriptionModelId">Identifier of the transcription model at the provider.</param>
/// <param name="TranscriptionPricing">Transcription pricing (tokens or minutes).</param>
public sealed record RealtimeModelRoute(
    string ModelAlias,
    string Provider,
    string ProviderType,
    string ModelId,
    ModelPricing? Pricing,
    string? TranscriptionAlias,
    string? TranscriptionModelId,
    ModelPricing? TranscriptionPricing);

/// <summary>Route of a voice task: models in the order they are tried when a session is established, and session limits.</summary>
/// <param name="Task">Task name.</param>
/// <param name="Candidates">Primary model and fallbacks.</param>
/// <param name="Settings">Conversation settings from configuration.</param>
/// <param name="MaxSessionSeconds">Longest session (0 — no limit).</param>
/// <param name="MaxSessionCost">Highest session cost (null — no limit).</param>
public sealed record RealtimeTaskRoute(
    string Task,
    IReadOnlyList<RealtimeModelRoute> Candidates,
    RealtimeTaskOptions Settings,
    int MaxSessionSeconds,
    decimal? MaxSessionCost)
{
    public RealtimeModelRoute Primary => Candidates[0];

    /// <summary>Maximum number of conversation turns (null — no limit).</summary>
    public int? MaxTurns { get; init; }

    /// <summary>Timeout for establishing a session on one model (<c>Realtime:ConnectTimeoutSeconds</c>); used to derive the task check timeout.</summary>
    public int ConnectTimeoutSeconds { get; init; } = 15;
}

/// <summary>Voice tasks from configuration: validation at startup (fail-closed) and merging of options from code with configuration.</summary>
internal static class RealtimeCatalog
{
    private static readonly string[] TurnTypes = ["server_vad", "semantic_vad", "none"];
    private static readonly string[] Eagerness = ["low", "medium", "high", "auto"];
    private static readonly string[] NoiseTypes = ["near_field", "far_field", "none"];
    private static readonly string[] Modalities = ["audio", "text"];

    /// <summary>Configuration errors of voice tasks.</summary>
    /// <param name="options">Ziarno configuration.</param>
    /// <param name="supportsRealtime">Whether the provider with this name supports realtime.</param>
    /// <param name="builtInTranscription">
    /// Whether this provider's session model transcribes the input itself (Gemini Live). A separate transcription model is then not
    /// needed and the transcription cost is part of the model's usage.
    /// </param>
    /// <param name="realtimeErrors">Provider configuration errors that concern voice only (e.g. Vertex in the global location).</param>
    public static List<string> Validate(
        ZiarnoOptions options,
        Func<string, bool> supportsRealtime,
        Func<string, bool>? builtInTranscription = null,
        Func<string, IEnumerable<string>>? realtimeErrors = null)
    {
        builtInTranscription ??= _ => false;
        var errors = new List<string>();
        var checkedProviders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var realtime = options.Realtime;
        if (realtime.MaxSessionSeconds is < 0 or > TimerLimits.MaxSeconds)
        {
            errors.Add($"Realtime:MaxSessionSeconds must be 0 (no limit) to {TimerLimits.MaxSeconds}.");
        }

        if (realtime.MaxSessionCost < 0)
        {
            errors.Add("Realtime:MaxSessionCost must not be negative.");
        }

        if (realtime.ConnectTimeoutSeconds is <= 0 or > TimerLimits.MaxSeconds)
        {
            errors.Add($"Realtime:ConnectTimeoutSeconds must be > 0 and at most {TimerLimits.MaxSeconds}.");
        }

        foreach (var (name, task) in realtime.Tasks)
        {
            var path = $"Realtime:Tasks:{name}";
            if (string.IsNullOrWhiteSpace(task.Model))
            {
                errors.Add($"{path}: Model is missing (an alias from Models).");
                continue;
            }

            var maxCost = task.MaxSessionCost ?? realtime.MaxSessionCost;
            var costsRequired = maxCost is > 0;
            var aliases = new List<string> { task.Model };
            aliases.AddRange(task.Fallback);
            foreach (var alias in aliases)
            {
                if (!options.Models.TryGetValue(alias, out var model))
                {
                    errors.Add($"{path}: model '{alias}' does not exist in Models.");
                    continue;
                }

                if (!options.Providers.TryGetValue(model.Provider, out _))
                {
                    continue; // reported by the model validation
                }

                if (!supportsRealtime(model.Provider))
                {
                    errors.Add($"{path}: model '{alias}' — provider '{model.Provider}' does not support realtime voice.");
                }
                else if (realtimeErrors is not null && checkedProviders.Add(model.Provider))
                {
                    errors.AddRange(realtimeErrors(model.Provider).Select(e => $"Providers:{model.Provider}: {e}"));
                }

                var resolvedModelPricing = ZiarnoCatalog.ResolvePricing(options, model, ZiarnoCatalog.MapRetired(options, model.Model, []));
                if (costsRequired && resolvedModelPricing is not { AudioInputPerMillion: not null, AudioOutputPerMillion: not null })
                {
                    errors.Add(
                        $"{path}: the task has a session cost limit (MaxSessionCost), but model '{alias}' has no pricing with audio prices " +
                        "(Pricing:AudioInputPerMillion and AudioOutputPerMillion) — the conversation cost would be understated.");
                }

                if (task.Transcription is { Model.Length: > 0 } transcription
                    && !builtInTranscription(model.Provider)
                    && FindTranscription(options, transcription, model.Provider) is null)
                {
                    errors.Add(
                        $"{path}: no transcription model at provider '{model.Provider}' (model '{alias}') — add one in " +
                        "Transcription:Model or Transcription:Fallback (Azure looks for the transcription deployment on the same resource).");
                }
            }

            if (task.Transcription is { } t)
            {
                if (string.IsNullOrWhiteSpace(t.Model))
                {
                    errors.Add($"{path}:Transcription: Model is missing (alias of a transcription model from Models).");
                }

                foreach (var alias in new[] { t.Model }.Concat(t.Fallback).Where(a => !string.IsNullOrWhiteSpace(a)))
                {
                    if (!options.Models.TryGetValue(alias, out var model))
                    {
                        errors.Add($"{path}:Transcription: model '{alias}' does not exist in Models.");
                    }
                    else if (costsRequired
                        && ZiarnoCatalog.ResolvePricing(options, model, ZiarnoCatalog.MapRetired(options, model.Model, [])) is not ({ AudioInputPerMillion: not null } or { AudioInputPerMinute: not null }))
                    {
                        errors.Add(
                            $"{path}:Transcription: the task has a session cost limit, but transcription model '{alias}' has no audio price " +
                            "(Pricing:AudioInputPerMillion or AudioInputPerMinute).");
                    }
                }
            }

            // An entry for a model outside the task is allowed when the model exists: the configuration can then be ready for a provider
            // switch by changing only Model/Fallback. A typo is still an error.
            foreach (var alias in task.Voices.Keys.Where(a => !aliases.Contains(a, StringComparer.OrdinalIgnoreCase) && !options.Models.ContainsKey(a)))
            {
                errors.Add($"{path}:Voices: '{alias}' is not a model of this task and does not exist in Models.");
            }

            if (task.Reasoning is not null && !ReasoningLevels.TryParse(task.Reasoning, out _))
            {
                errors.Add($"{path}:Reasoning: unknown level '{task.Reasoning}' (allowed: none, low, medium, high, xhigh).");
            }

            if (task.TurnDetection is { } turn)
            {
                CheckOneOf(errors, $"{path}:TurnDetection:Type", turn.Type, TurnTypes);
                CheckOneOf(errors, $"{path}:TurnDetection:Eagerness", turn.Eagerness, Eagerness);
                if (turn.Threshold is < 0 or > 1)
                {
                    errors.Add($"{path}:TurnDetection:Threshold must be in the range 0–1.");
                }

                if (turn.SilenceMs is < 0 || turn.PrefixPaddingMs is < 0)
                {
                    errors.Add($"{path}:TurnDetection: SilenceMs and PrefixPaddingMs must not be negative.");
                }
            }

            CheckOneOf(errors, $"{path}:NoiseReduction", task.NoiseReduction, NoiseTypes);
            foreach (var modality in task.OutputModalities ?? [])
            {
                CheckOneOf(errors, $"{path}:OutputModalities", modality, Modalities);
            }

            if (task.MaxOutputTokens is < 1)
            {
                errors.Add($"{path}:MaxOutputTokens must be ≥ 1.");
            }

            foreach (var (alias, tokens) in task.MaxOutputTokensByModel)
            {
                if (!aliases.Contains(alias, StringComparer.OrdinalIgnoreCase) && !options.Models.ContainsKey(alias))
                {
                    errors.Add($"{path}:MaxOutputTokensByModel: '{alias}' is not a model of this task and does not exist in Models.");
                }
                else if (tokens < 1)
                {
                    errors.Add($"{path}:MaxOutputTokensByModel:{alias} must be ≥ 1.");
                }
            }

            if (task.Truncation is { } truncation)
            {
                errors.AddRange(TruncationErrors(truncation, $"{path}:Truncation"));
            }

            if (task.MaxSessionSeconds is < 0 || task.MaxSessionCost is < 0)
            {
                errors.Add($"{path}: MaxSessionSeconds and MaxSessionCost must not be negative (0 — no limit).");
            }

            if (task.MaxSessionSeconds is > TimerLimits.MaxSeconds)
            {
                errors.Add($"{path}: MaxSessionSeconds must be at most {TimerLimits.MaxSeconds} (0 — no limit).");
            }

            if (task.MaxTurns is < 0)
            {
                errors.Add($"{path}:MaxTurns must not be negative (0 — no limit).");
            }

            if (task.CheckTimeoutSeconds is <= 0)
            {
                errors.Add($"{path}:CheckTimeoutSeconds must be positive (omit it to have it computed).");
            }
        }

        return errors;
    }

    /// <summary>
    /// Warnings for a task that combines Gemini Live with OpenAI/Azure (a provider switch, or a fallback at another provider): things that
    /// do no harm with one provider but do after a switch. A <c>Voice</c> without an entry in <c>Voices</c> goes to the other provider's
    /// model (voice names differ — Aoede/Puck at Gemini, marin/cedar at OpenAI), and an OpenAI/Azure model without <c>Transcription</c>
    /// does not transcribe the user's utterances (Gemini does it itself). In addition, for every Gemini model: settings that Gemini Live
    /// does not have (<c>NoiseReduction</c>, <c>Truncation</c>, <c>semantic_vad</c>, <c>CreateResponse: false</c>). These are only log
    /// warnings on the first use of the task, because the configuration may be intentional.
    /// </summary>
    private static void SwitchWarnings(string task, RealtimeTaskOptions settings, List<RealtimeModelRoute> candidates, List<string> found)
    {
        static bool IsGemini(RealtimeModelRoute c) => c.ProviderType is "Vertex" or "GeminiApi";

        // Settings without a Gemini Live equivalent: the application should know that they stop working after a switch.
        foreach (var gemini in candidates.Where(IsGemini))
        {
            var skipped = new List<string>();
            if (!string.IsNullOrWhiteSpace(settings.NoiseReduction))
            {
                skipped.Add("NoiseReduction");
            }

            if (settings.Truncation is not null)
            {
                skipped.Add("Truncation (Gemini has its own context window: LiveCompressionTriggerTokens)");
            }

            if (string.Equals(settings.TurnDetection?.Type?.Trim(), "semantic_vad", StringComparison.OrdinalIgnoreCase))
            {
                skipped.Add("TurnDetection:Type semantic_vad (Gemini detects speech automatically)");
            }

            if (settings.TurnDetection?.CreateResponse == false)
            {
                skipped.Add("TurnDetection:CreateResponse false");
            }

            if (skipped.Count > 0)
            {
                found.Add($"Realtime:Tasks:{task}: model '{gemini.ModelAlias}' (Gemini Live) ignores: {string.Join(", ", skipped)}.");
            }
        }

        if (!candidates.Any(IsGemini) || candidates.All(IsGemini))
        {
            return;
        }

        // The voice from Voice would reach models of both families, so one of them would get a foreign voice name. No warning when only one
        // family receives the shared Voice and the other has entries in Voices.
        var withoutVoice = candidates.Where(c => !PerModel(settings.Voices, c.ModelAlias, out var v) || string.IsNullOrWhiteSpace(v)).ToList();
        var sharedVoice = !string.IsNullOrWhiteSpace(settings.Voice) && withoutVoice.Any(IsGemini) && !withoutVoice.All(IsGemini);
        foreach (var candidate in candidates)
        {
            if (sharedVoice && withoutVoice.Contains(candidate))
            {
                found.Add($"Realtime:Tasks:{task}: the task combines Gemini Live and OpenAI/Azure, and model '{candidate.ModelAlias}' has no voice in Voices — " +
                    $"it will get '{settings.Voice}' from Voice, together with the other provider's models (voice names differ between providers).");
            }

            if (!IsGemini(candidate) && candidate.TranscriptionAlias is null)
            {
                found.Add($"Realtime:Tasks:{task}: model '{candidate.ModelAlias}' (OpenAI/Azure) has no Transcription — after a switch from Gemini " +
                    "the conversation will have no text of the user's utterances (Gemini transcribes by itself, OpenAI needs a transcription model).");
            }
        }
    }

    /// <summary>Route of a task (the configuration has already been validated at startup).</summary>
    public static RealtimeTaskRoute Build(ZiarnoOptions options, string task) => Build(options, task, out _);

    /// <summary>Route of a task with warnings to log (retired models that were replaced).</summary>
    public static RealtimeTaskRoute Build(ZiarnoOptions options, string task, out IReadOnlyList<string> warnings)
    {
        if (!options.Realtime.Tasks.TryGetValue(task, out var settings))
        {
            var known = options.Realtime.Tasks.Count == 0 ? "(no voice tasks in the configuration)" : string.Join(", ", options.Realtime.Tasks.Keys.Order());
            throw new InvalidOperationException($"Ziarno: there is no voice task '{task}' (Ziarno:Realtime:Tasks). Available: {known}.");
        }

        var found = new List<string>();
        var candidates = new[] { settings.Model }.Concat(settings.Fallback).Select(alias =>
        {
            var model = options.Models[alias];
            var provider = options.Providers[model.Provider];
            string? transcriptionAlias = settings.Transcription is { Model.Length: > 0 } t ? FindTranscription(options, t, model.Provider) : null;
            var transcription = transcriptionAlias is null ? null : options.Models[transcriptionAlias];
            var effectiveModel = ZiarnoCatalog.MapRetired(options, model.Model, found);
            var effectiveTranscription = transcription is null ? null : ZiarnoCatalog.MapRetired(options, transcription.Model, found);
            return new RealtimeModelRoute(
                alias,
                model.Provider,
                provider.Type,
                effectiveModel,
                ZiarnoCatalog.ResolvePricing(options, model, effectiveModel),
                transcriptionAlias,
                effectiveTranscription,
                transcription is null ? null : ZiarnoCatalog.ResolvePricing(options, transcription, effectiveTranscription!));
        }).ToList();

        SwitchWarnings(task, settings, candidates, found);
        warnings = [.. found.Distinct()];
        var seconds = settings.MaxSessionSeconds ?? options.Realtime.MaxSessionSeconds;
        var cost = settings.MaxSessionCost ?? options.Realtime.MaxSessionCost;
        return new RealtimeTaskRoute(task, candidates, settings, Math.Max(seconds, 0), cost is > 0 ? cost : null)
        {
            MaxTurns = settings.MaxTurns is > 0 ? settings.MaxTurns : null,
            ConnectTimeoutSeconds = options.Realtime.ConnectTimeoutSeconds,
        };
    }

    /// <summary>
    /// Session options for the provider: task configuration + options from code. The model comes from the route; the voice and limits from
    /// configuration (when set); task instructions precede the instructions from code (as in chat); tools, audio format and the rest come
    /// from code, or from configuration when code does not set them. The transcription model always comes from configuration (pricing);
    /// its language and prompt come from code when given.
    /// </summary>
    /// <param name="route">Task route.</param>
    /// <param name="candidate">Model on which the session is created.</param>
    /// <param name="code">Options from code (when establishing the session or in <c>SessionUpdate</c>).</param>
    /// <param name="previous">
    /// Session options before the update: tools and the tool mode are kept when the update does not give them (the provider keeps them too,
    /// and the tool loop reads them from the session options).
    /// </param>
    public static ZiarnoRealtimeSessionOptions Merge(
        RealtimeTaskRoute route, RealtimeModelRoute candidate, RealtimeSessionOptions? code, RealtimeSessionOptions? previous = null)
    {
        var task = route.Settings;
        var extra = code as ZiarnoRealtimeSessionOptions;
        if (route.MaxSessionCost is not null && candidate.TranscriptionModelId is null && code?.TranscriptionOptions is { ModelId.Length: > 0 })
        {
            throw new InvalidOperationException(
                $"Ziarno: voice task '{route.Task}' has a session cost limit — set the transcription model in configuration " +
                "(Realtime:Tasks:…:Transcription, with pricing), not in code; otherwise the transcription cost would be unknown.");
        }

        if (extra?.Truncation is { } codeTruncation && TruncationErrors(codeTruncation, "Truncation").FirstOrDefault() is { } truncationError)
        {
            throw new InvalidOperationException($"Ziarno: voice task '{route.Task}' — options from code: {truncationError}");
        }

        ReasoningLevels.TryParse(task.Reasoning, out var reasoning);
        var instructions = string.Join("\n\n", new[] { task.Instructions, code?.Instructions }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var transcription = MergeTranscription(task.Transcription, task.Language, candidate, code?.TranscriptionOptions);

        // The per-model voice takes precedence: providers have different voices (OpenAI "marin", Gemini "Aoede"), and a task may have
        // fallback models at another provider.
        var voice = PerModel(task.Voices, candidate.ModelAlias, out var perModel) && !string.IsNullOrWhiteSpace(perModel) ? perModel
            : !string.IsNullOrWhiteSpace(task.Voice) ? task.Voice
            : code?.Voice;
        var toolMode = code?.ToolMode ?? previous?.ToolMode;
        return new ZiarnoRealtimeSessionOptions
        {
            SessionKind = code?.SessionKind ?? RealtimeSessionKind.Conversation,
            Model = candidate.ModelId,
            Instructions = instructions.Length == 0 ? null : instructions,
            Voice = voice,
            InputAudioFormat = code?.InputAudioFormat,
            OutputAudioFormat = code?.OutputAudioFormat,
            TranscriptionOptions = transcription,
            MaxOutputTokens = PerModel(task.MaxOutputTokensByModel, candidate.ModelAlias, out var limit) ? limit : code?.MaxOutputTokens ?? task.MaxOutputTokens,
            OutputModalities = code?.OutputModalities ?? task.OutputModalities,
            Tools = toolMode switch
            {
                NoneChatToolMode => SwitchedOff(code?.Tools ?? previous?.Tools),
                RequiredChatToolMode { RequiredFunctionName: { } required } => OnlyRequired(WithoutApprovalBypass(code?.Tools ?? previous?.Tools), required),
                _ => WithoutApprovalBypass(code?.Tools ?? previous?.Tools),
            },
            ToolMode = toolMode,
            VoiceActivityDetection = code?.VoiceActivityDetection,
            RawRepresentationFactory = code?.RawRepresentationFactory,
            Reasoning = extra?.Reasoning ?? reasoning,
            TurnDetection = extra?.TurnDetection ?? task.TurnDetection,
            NoiseReduction = extra?.NoiseReduction ?? task.NoiseReduction,
            Language = extra?.Language ?? task.Language,
            Truncation = extra?.Truncation ?? task.Truncation,
            CallId = extra?.CallId ?? (previous as ZiarnoRealtimeSessionOptions)?.CallId,
            CallModel = extra?.CallModel ?? (previous as ZiarnoRealtimeSessionOptions)?.CallModel,

            // For Gemini a configuration change sends the instructions again, so the conversation history must stay in them.
            Continuation = extra?.Continuation ?? (previous as ZiarnoRealtimeSessionOptions)?.Continuation,
        };
    }

    /// <summary>Options from code after an update: the fields given in the update, the others from the previous options from code (before merging with the task).</summary>
    public static ZiarnoRealtimeSessionOptions Overlay(RealtimeSessionOptions? previous, RealtimeSessionOptions? update)
    {
        var before = previous as ZiarnoRealtimeSessionOptions;
        var extra = update as ZiarnoRealtimeSessionOptions;

        // Both fields describe the same speech detection, and for the providers "disabled" in either of them wins: enabling it with one field
        // therefore clears an earlier disabling given with the other.
        var previousVad = extra?.TurnDetection is not null && previous?.VoiceActivityDetection is { Enabled: false }
            ? null : previous?.VoiceActivityDetection;
        var previousTurn = update?.VoiceActivityDetection is { Enabled: true }
            && string.Equals(before?.TurnDetection?.Type?.Trim(), "none", StringComparison.OrdinalIgnoreCase)
            ? null : before?.TurnDetection;
        return new ZiarnoRealtimeSessionOptions
        {
            SessionKind = update?.SessionKind ?? previous?.SessionKind ?? RealtimeSessionKind.Conversation,
            Model = update?.Model ?? previous?.Model,
            Instructions = update?.Instructions ?? previous?.Instructions,
            Voice = update?.Voice ?? previous?.Voice,
            InputAudioFormat = update?.InputAudioFormat ?? previous?.InputAudioFormat,
            OutputAudioFormat = update?.OutputAudioFormat ?? previous?.OutputAudioFormat,
            TranscriptionOptions = update?.TranscriptionOptions ?? previous?.TranscriptionOptions,
            MaxOutputTokens = update?.MaxOutputTokens ?? previous?.MaxOutputTokens,
            OutputModalities = update?.OutputModalities ?? previous?.OutputModalities,
            Tools = update?.Tools ?? previous?.Tools,
            ToolMode = update?.ToolMode ?? previous?.ToolMode,
            VoiceActivityDetection = update?.VoiceActivityDetection ?? previousVad,
            RawRepresentationFactory = update?.RawRepresentationFactory ?? previous?.RawRepresentationFactory,
            Reasoning = extra?.Reasoning ?? before?.Reasoning,
            TurnDetection = extra?.TurnDetection ?? previousTurn,
            NoiseReduction = extra?.NoiseReduction ?? before?.NoiseReduction,
            Language = extra?.Language ?? before?.Language,
            Truncation = extra?.Truncation ?? before?.Truncation,
            CallId = extra?.CallId ?? before?.CallId,
            CallModel = extra?.CallModel ?? before?.CallModel,
            Continuation = extra?.Continuation ?? before?.Continuation,
        };
    }

    /// <summary>Copy of the options from code with a call identifier (sideband channel); everything else is unchanged.</summary>
    public static ZiarnoRealtimeSessionOptions WithCall(RealtimeSessionOptions? code, string callId, string? callModel)
    {
        var extra = code as ZiarnoRealtimeSessionOptions;
        return new ZiarnoRealtimeSessionOptions
        {
            SessionKind = code?.SessionKind ?? RealtimeSessionKind.Conversation,
            Model = code?.Model,
            Instructions = code?.Instructions,
            Voice = code?.Voice,
            InputAudioFormat = code?.InputAudioFormat,
            OutputAudioFormat = code?.OutputAudioFormat,
            TranscriptionOptions = code?.TranscriptionOptions,
            MaxOutputTokens = code?.MaxOutputTokens,
            OutputModalities = code?.OutputModalities,
            Tools = code?.Tools,
            ToolMode = code?.ToolMode,
            VoiceActivityDetection = code?.VoiceActivityDetection,
            RawRepresentationFactory = code?.RawRepresentationFactory,
            Reasoning = extra?.Reasoning,
            TurnDetection = extra?.TurnDetection,
            NoiseReduction = extra?.NoiseReduction,
            Language = extra?.Language,
            Truncation = extra?.Truncation,
            CallId = callId,
            CallModel = callModel,
        };
    }

    /// <summary>Tools from code as the voice model gets them (tools that require approval are not executed).</summary>
    public static List<AITool>? VoiceTools(IEnumerable<AITool>? tools) => WithoutApprovalBypass(tools?.ToList());

    /// <summary>
    /// The realtime tool loop in Microsoft.Extensions.AI does not know approvals (<see cref="ApprovalRequiredAIFunction"/>, the
    /// <c>Suggest</c> mode in <see cref="Tools.Toolbox"/>) and would execute a write without consent. In voice such a tool is not executed:
    /// the model is told that the operation needs confirmation in the application (fail-closed).
    /// </summary>
    private static List<AITool>? WithoutApprovalBypass(IReadOnlyList<AITool>? tools) =>
        tools?.Select(tool => tool is AIFunction function && (tool is ApprovalRequiredAIFunction || tool.GetService<ApprovalRequiredAIFunction>() is not null)
            ? new NotExecutedFunction(function, NotApprovedMessage)
            : tool).ToList();

    /// <summary>
    /// Tools in a session with <see cref="ChatToolMode.None"/>. The realtime tool loop executes every call it receives and does not look at the
    /// mode, so a model that calls a tool anyway gets a refusal. A later update with another mode brings the tools from code back.
    /// </summary>
    private static List<AITool>? SwitchedOff(IReadOnlyList<AITool>? tools) =>
        tools?.Select(tool => tool is AIFunction function ? new NotExecutedFunction(function, SwitchedOffMessage) : tool).ToList();

    private static string NotApprovedMessage =>
        (ZiarnoTexts.Polish
            ? "Ta operacja wymaga potwierdzenia przez użytkownika w aplikacji i w rozmowie głosowej nie została wykonana. "
            : "This operation requires the user's confirmation in the application and was not performed in the voice conversation. ") +
        (ZiarnoTexts.Polish
            ? "Powiedz użytkownikowi, co chcesz zrobić, i poproś, żeby zatwierdził to w aplikacji."
            : "Tell the user what you want to do and ask them to approve it in the application.");

    private static string SwitchedOffMessage => ZiarnoTexts.Polish
        ? "Narzędzia są teraz wyłączone w tej rozmowie, więc operacja nie została wykonana. Odpowiedz bez narzędzi."
        : "Tools are switched off in this conversation now, so the operation was not performed. Answer without tools.";

    /// <summary>
    /// The mode names the only function the model may call. A model can still call another one it knows (from the declarations or from
    /// earlier in the conversation), so the others answer with a message, for every provider.
    /// </summary>
    private static IReadOnlyList<AITool>? OnlyRequired(IReadOnlyList<AITool>? tools, string required) => tools is null
        ? null
        : [.. tools.Select(tool => tool is AIFunction function and not NotExecutedFunction && function.Name != required
            ? new NotExecutedFunction(function, OnlyRequiredMessage(required))
            : tool)];

    private static string OnlyRequiredMessage(string required) => ZiarnoTexts.Polish
        ? $"Teraz wolno wywołać tylko narzędzie „{required}”, więc ta operacja nie została wykonana."
        : $"Only the tool '{required}' may be called now, so this operation was not performed.";

    /// <summary>The names of the functions that the tool mode of the options lets the model call.</summary>
    internal static bool Allows(ChatToolMode? mode, string name) => mode switch
    {
        NoneChatToolMode => false,
        RequiredChatToolMode { RequiredFunctionName: { } required } => name == required,
        _ => true,
    };

    /// <summary>The mode of one response lets the model call nothing that the mode of the session forbids.</summary>
    internal static bool Narrows(ChatToolMode response, ChatToolMode session) => session switch
    {
        NoneChatToolMode => response is NoneChatToolMode,
        RequiredChatToolMode { RequiredFunctionName: { } required } => response is NoneChatToolMode
            || (response is RequiredChatToolMode { RequiredFunctionName: { } name } && name == required),
        _ => true,
    };

    internal static string Name(ChatToolMode mode) => mode switch
    {
        NoneChatToolMode => "None",
        AutoChatToolMode => "Auto",
        RequiredChatToolMode { RequiredFunctionName: { } name } => $"RequireSpecific(\"{name}\")",
        RequiredChatToolMode => "RequireAny",
        _ => mode.ToString() ?? "",
    };

    /// <summary>A tool of which the model only gets the description: a call returns the message instead of executing it.</summary>
    private sealed class NotExecutedFunction(AIFunction inner, string message) : DelegatingAIFunction(inner)
    {
        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) =>
            ValueTask.FromResult<object?>(message);
    }

    private static TranscriptionOptions? MergeTranscription(
        RealtimeTranscriptionOptions? config, string? language, RealtimeModelRoute candidate, TranscriptionOptions? code)
    {
        if (candidate.TranscriptionModelId is null)
        {
            // No transcription model from configuration for this provider: use the model from code as given (without pricing, so the
            // transcription cost is unknown). For a provider with built-in transcription (Gemini Live) only the language and prompt remain.
            if (code is null && config is null)
            {
                return null;
            }

            return new TranscriptionOptions
            {
                ModelId = code?.ModelId,
                SpeechLanguage = code?.SpeechLanguage ?? config?.Language ?? PrimaryLanguage(language),
                Prompt = code?.Prompt ?? config?.Prompt,
            };
        }

        return new TranscriptionOptions
        {
            ModelId = candidate.TranscriptionModelId,
            SpeechLanguage = code?.SpeechLanguage ?? config?.Language ?? PrimaryLanguage(language),
            Prompt = code?.Prompt ?? config?.Prompt,
        };
    }

    /// <summary>"pl-PL" → "pl" (OpenAI transcription accepts ISO-639-1).</summary>
    private static string? PrimaryLanguage(string? language) =>
        string.IsNullOrWhiteSpace(language) ? null : language.Split('-', '_')[0].Trim().ToLowerInvariant();

    private static string? FindTranscription(ZiarnoOptions options, RealtimeTranscriptionOptions transcription, string provider) =>
        new[] { transcription.Model }.Concat(transcription.Fallback)
            .FirstOrDefault(alias => !string.IsNullOrWhiteSpace(alias)
                && options.Models.TryGetValue(alias, out var model)
                && string.Equals(model.Provider, provider, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Per-model entry, case-insensitive like the validation, also when code replaced the dictionary with one that uses another comparer.
    /// </summary>
    private static bool PerModel<T>(Dictionary<string, T> perModel, string alias, [MaybeNullWhen(false)] out T value)
    {
        if (perModel.TryGetValue(alias, out value))
        {
            return true;
        }

        var found = perModel.FirstOrDefault(kv => string.Equals(kv.Key, alias, StringComparison.OrdinalIgnoreCase));
        value = found.Value;
        return found.Key is not null;
    }

    /// <summary>Errors in the context truncation settings: checked at startup for configuration, when establishing a session for code.</summary>
    internal static IEnumerable<string> TruncationErrors(RealtimeTruncationOptions truncation, string path)
    {
        var type = truncation.Type?.Trim().ToLowerInvariant();
        if (type is not ("auto" or "disabled" or "retention_ratio"))
        {
            yield return $"{path}:Type: unknown value '{truncation.Type}' (allowed: auto, disabled, retention_ratio).";
            yield break;
        }

        if (type == "retention_ratio")
        {
            if (truncation.RetentionRatio is not { } ratio || double.IsNaN(ratio) || ratio is < 0 or > 1)
            {
                yield return $"{path}:RetentionRatio: required with Type retention_ratio, in the range 0–1.";
            }

            if (truncation.PostInstructionsTokens is < 0)
            {
                yield return $"{path}:PostInstructionsTokens must not be negative.";
            }
        }
        else if (truncation.RetentionRatio is not null || truncation.PostInstructionsTokens is not null)
        {
            yield return $"{path}: RetentionRatio and PostInstructionsTokens are allowed only with Type retention_ratio.";
        }
    }

    private static void CheckOneOf(List<string> errors, string path, string? value, string[] allowed)
    {
        if (value is not null && !allowed.Contains(value.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            errors.Add($"{path}: unknown value '{value}' (allowed: {string.Join(", ", allowed)}).");
        }
    }
}
