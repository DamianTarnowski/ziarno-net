namespace Ziarno;

/// <summary>
/// Speech: synthesis tasks (<c>Ziarno:Speech:TextToSpeech</c>) and transcription tasks (<c>Ziarno:Speech:SpeechToText</c>) are separate
/// from chat and from realtime voice, because they have different settings (character voices, recording format, language). Models come
/// from the same catalog, <c>Ziarno:Models</c>; the pattern is the same as in <c>Ziarno:Realtime:Tasks</c>.
/// </summary>
public sealed class SpeechOptions
{
    /// <summary>Speech synthesis tasks (<c>ai.TextToSpeech("dialogs")</c>).</summary>
    public Dictionary<string, TextToSpeechTaskOptions> TextToSpeech { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Transcription tasks (<c>ai.SpeechToText("dictation")</c>).</summary>
    public Dictionary<string, SpeechToTextTaskOptions> SpeechToText { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Speech synthesis task: model, fallback models (the whole recording is made on one model; after a failure it starts over on the next
/// one), character voices per model, and recording settings.
/// </summary>
public sealed class TextToSpeechTaskOptions
{
    /// <summary>
    /// Value of a cast entry that means "no voice for this model". It removes an entry of the configuration file from a configuration
    /// overlay, including an environment variable (<c>Ziarno__Speech__TextToSpeech__dialogs__Voices__Anna__azure-hd=-</c>). An empty value
    /// works the same way, but Windows and .NET delete an empty environment variable instead of setting it, so "-" is more reliable.
    /// </summary>
    public const string NoVoice = "-";

    /// <summary>Model alias from <c>Ziarno:Models</c> (e.g. Azure Speech with HD voices, <c>gemini-3.8-flash-tts</c>, <c>gpt-4o-mini-tts</c>).</summary>
    public string Model { get; set; } = "";

    /// <summary>Fallback models in order (failure, limit, missing credentials, timeout).</summary>
    public List<string> Fallback { get; set; } = [];

    /// <summary>Voice used when code does not give one: a name from <see cref="Voices"/> (a character) or a provider voice directly.</summary>
    public string? Voice { get; set; }

    /// <summary>
    /// Cast: character (or an application voice, e.g. the Gemini voice name "Leda") → voice per model. The inner key is a model alias or a
    /// provider name, e.g. <c>{"Anna": {"azure-hd": "en-US-Emma:DragonHDLatestNeural", "gemini-tts": "Leda", "gpt-tts": "coral"}}</c>.
    /// A character on this list must have a voice for every model of the task (validated at startup), so the same character always speaks with
    /// the same voice of a given provider, also after a failover. A name outside the list goes to the provider unchanged (a provider voice).
    /// An empty entry or <see cref="NoVoice"/> is removed (configuration overlay); an entry for a model outside the task's route is ignored with
    /// a warning in the startup log, and a character with all entries removed disappears from the cast.
    /// </summary>
    public Dictionary<string, Dictionary<string, string>> Voices { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Content language (BCP-47, e.g. <c>pl-PL</c>): Azure — the <c>lang</c> tag for multilingual voices (en-US HD voices speak Polish with
    /// 0–1.6% WER only with it), Gemini — <c>speechConfig.languageCode</c>. OpenAI recognizes the language from the text.
    /// </summary>
    public string? Language { get; set; }

    /// <summary>Recording format: <c>wav</c> (default, 16-bit PCM mono), <c>pcm</c> (raw), <c>mp3</c>, <c>opus</c> (the last two only for a single text).</summary>
    public string? Format { get; set; }

    /// <summary>Style instruction (OpenAI <c>instructions</c> for gpt-4o-mini-tts; Gemini — a sentence before the text). Placed before the instruction from code.</summary>
    public string? Instructions { get; set; }

    /// <summary>Speech tempo (1 — normal): OpenAI <c>speed</c>, Azure <c>prosody rate</c>.</summary>
    public double? Speed { get; set; }

    /// <summary>
    /// Pause between lines concatenated by Ziarno (line-by-line synthesis) and between parts of a long dialog, in milliseconds (default 300).
    /// </summary>
    public int? PauseMs { get; set; }

    /// <summary>Timeout of one request to the provider (replaces the provider's timeout); when it is exceeded, the next model is tried.</summary>
    public int? TimeoutSeconds { get; set; }

    /// <summary>
    /// Timeout in seconds for checking this task in <c>ai.CheckAsync()</c>. Takes precedence over the timeout from the call and over the
    /// computed one (like the chat setting <c>Tasks:{t}:CheckTimeoutSeconds</c>). Not set — computed.
    /// </summary>
    public int? CheckTimeoutSeconds { get; set; }

    /// <summary>
    /// Required data residency of the task (for example <c>eu</c>; <c>any</c> is an exception from <see cref="ComplianceOptions.Residency"/>). It
    /// applies to the primary and the fallback models. Not set: <see cref="ComplianceOptions.Residency"/>.
    /// </summary>
    public string? Residency { get; set; }

    /// <summary>
    /// Sensitive data: like <see cref="TaskOptions.Sensitive"/>, the task may use only <see cref="ModelOptions.Local"/> models, fallback models
    /// included.
    /// </summary>
    public bool Sensitive { get; set; }
}

/// <summary>Transcription task: model, fallback models, language and hint.</summary>
public sealed class SpeechToTextTaskOptions
{
    /// <summary>Model alias from <c>Ziarno:Models</c> (e.g. <c>gpt-transcribe</c>, a local Whisper server, <c>gemini-3.8-flash</c>).</summary>
    public string Model { get; set; } = "";

    public List<string> Fallback { get; set; } = [];

    /// <summary>Language of the recording (ISO-639-1 or BCP-47, e.g. <c>pl</c>); improves accuracy. Code can override it.</summary>
    public string? Language { get; set; }

    /// <summary>Hint (proper names, vocabulary): OpenAI <c>prompt</c>, Whisper <c>prompt</c>, in Gemini part of the instruction.</summary>
    public string? Prompt { get; set; }

    /// <summary>Timeout of one request (replaces the provider's timeout).</summary>
    public int? TimeoutSeconds { get; set; }

    /// <summary>
    /// Timeout in seconds for checking this task in <c>ai.CheckAsync()</c>. Takes precedence over the timeout from the call and over the
    /// computed one (like the chat setting <c>Tasks:{t}:CheckTimeoutSeconds</c>). Not set — computed.
    /// </summary>
    public int? CheckTimeoutSeconds { get; set; }

    /// <summary>
    /// Required data residency of the task (for example <c>eu</c>; <c>any</c> is an exception from <see cref="ComplianceOptions.Residency"/>). It
    /// applies to the primary and the fallback models. Not set: <see cref="ComplianceOptions.Residency"/>.
    /// </summary>
    public string? Residency { get; set; }

    /// <summary>
    /// Sensitive data: like <see cref="TaskOptions.Sensitive"/>, the task may use only <see cref="ModelOptions.Local"/> models, fallback models
    /// included.
    /// </summary>
    public bool Sensitive { get; set; }
}
