using Microsoft.Extensions.AI;

namespace Ziarno;

/// <summary>A dialog line to record: who speaks, what they say and (optionally) in which language.</summary>
/// <param name="Speaker">Character: a cast key from <c>Speech:TextToSpeech:{task}:Voices</c> or from <see cref="ZiarnoTextToSpeechOptions.SpeakerVoices"/>.</param>
/// <param name="Text">Content of the line (plain text, no SSML).</param>
public sealed record SpeechTurn(string Speaker, string Text)
{
    /// <summary>Language of the line (BCP-47) when different from the task's language, e.g. a Polish explanation in an English dialog.</summary>
    public string? Language { get; init; }
}

/// <summary>
/// Ziarno's synthesis options: a subclass of <see cref="TextToSpeechOptions"/>, so it works with the regular
/// <c>GetAudioAsync(text, options)</c>. For a dialog use <see cref="Turns"/> (the text of the call is then ignored) or the shortcut
/// <c>GetDialogAudioAsync</c>. Ziarno passes the same class to the provider, with voices already turned into the provider's voices.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental("MEAI001")]
public sealed class ZiarnoTextToSpeechOptions : TextToSpeechOptions
{
    /// <summary>Dialog lines: one recording with a voice for each character.</summary>
    public IReadOnlyList<SpeechTurn>? Turns { get; set; }

    /// <summary>
    /// Character → voice (a character from the task's cast or a provider voice). Without an entry the character itself is the cast key. The
    /// provider receives voices here that are already turned into its own.
    /// </summary>
    public IReadOnlyDictionary<string, string>? SpeakerVoices { get; set; }

    /// <summary>The text is an SSML document (only providers with SSML — Azure Speech; other models of the task are then skipped).</summary>
    public bool Ssml { get; set; }

    /// <summary>Style instruction (appended after the task's instruction).</summary>
    public string? Instructions { get; set; }

    /// <summary>Pause between concatenated lines and parts in ms (null — from the task, default 300).</summary>
    public int? PauseMs { get; set; }

    /// <summary>
    /// Progressive synthesis in chunks at sentence boundaries in <c>GetStreamingAudioAsync</c>: the first chunk is short
    /// (<see cref="FirstChunkMaxChars"/>, default 220 characters) for the lowest time to first audio, and the following ones are longer
    /// (<see cref="SubsequentChunkMaxChars"/>, default 800 characters). Each <c>AudioUpdating</c> update carries an independent audio clip
    /// (<see cref="DataContent"/>) for its chunk; consume them as a stream (or collect every <see cref="DataContent"/> from <c>Contents</c>).
    /// <see cref="ZiarnoSpeechExtensions.GetAudio"/> returns only the first clip. Regular failover works before the first chunk is emitted;
    /// after that the model stays fixed (the voice never changes in the middle of playback). Does not apply to SSML or dialogs
    /// (<see cref="Turns"/>). Default <c>false</c>.
    /// </summary>
    public bool StreamBySentence { get; set; }

    /// <summary>
    /// Character limit of the first chunk with <see cref="StreamBySentence"/> (null — <see cref="SpeechText.DefaultFirstChunkMaxChars"/>,
    /// additionally capped by the model's character limit if the provider has one). Must be positive.
    /// </summary>
    public int? FirstChunkMaxChars { get; set; }

    /// <summary>
    /// Character limit of subsequent chunks with <see cref="StreamBySentence"/> (null — <see cref="SpeechText.DefaultSubsequentChunkMaxChars"/>,
    /// additionally capped by the model's character limit if the provider has one). Must be positive.
    /// </summary>
    public int? SubsequentChunkMaxChars { get; set; }

    /// <summary>
    /// Cleans the text (or the lines in <see cref="Turns"/>) before synthesis with <see cref="SpeechText.ToSpeakable"/>: removes Markdown
    /// syntax, code blocks, citations <c>[1]</c>/<c>[S1]</c> and bare URLs. Not allowed with <see cref="Ssml"/> = <c>true</c>.
    /// Default <c>false</c>.
    /// </summary>
    public bool StripMarkdown { get; set; }

    /// <summary>The same as <see cref="Copy"/>, so that <c>ConfigureOptions</c> of Microsoft.Extensions.AI keeps the fields of this class.</summary>
    public override TextToSpeechOptions Clone() => Copy();

    /// <summary>Copy of the options (dictionaries are not shared).</summary>
    public ZiarnoTextToSpeechOptions Copy() => new()
    {
        ModelId = ModelId,
        VoiceId = VoiceId,
        Language = Language,
        AudioFormat = AudioFormat,
        Speed = Speed,
        Pitch = Pitch,
        Volume = Volume,
        AdditionalProperties = AdditionalProperties?.Clone(),
        RawRepresentationFactory = RawRepresentationFactory,
        Turns = Turns,
        SpeakerVoices = SpeakerVoices,
        Ssml = Ssml,
        Instructions = Instructions,
        PauseMs = PauseMs,
        StreamBySentence = StreamBySentence,
        FirstChunkMaxChars = FirstChunkMaxChars,
        SubsequentChunkMaxChars = SubsequentChunkMaxChars,
        StripMarkdown = StripMarkdown,
    };
}

/// <summary>Transcription options passed to the provider: recording type, hint and model reasoning (Gemini).</summary>
[System.Diagnostics.CodeAnalysis.Experimental("MEAI001")]
public sealed class ZiarnoSpeechToTextOptions : SpeechToTextOptions
{
    /// <summary>Recording type (e.g. <c>audio/wav</c>), detected from the file header.</summary>
    public string? MediaType { get; set; }

    /// <summary>Hint: proper names, vocabulary.</summary>
    public string? Prompt { get; set; }

    /// <summary>Reasoning of a general model (Gemini through <c>generateContent</c>) from the model configuration.</summary>
    public ReasoningEffort? Reasoning { get; set; }

    /// <summary>Copy of the options with the fields of this class (dictionaries are not shared).</summary>
    public override SpeechToTextOptions Clone() => new ZiarnoSpeechToTextOptions
    {
        ModelId = ModelId,
        SpeechLanguage = SpeechLanguage,
        TextLanguage = TextLanguage,
        SpeechSampleRate = SpeechSampleRate,
        AdditionalProperties = AdditionalProperties?.Clone(),
        RawRepresentationFactory = RawRepresentationFactory,
        MediaType = MediaType,
        Prompt = Prompt,
        Reasoning = Reasoning,
    };
}

/// <summary>Shortcuts for dialog synthesis and for reading speech results.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("MEAI001")]
public static class ZiarnoSpeechExtensions
{
    /// <summary>
    /// One recording of a dialog: a voice per character from the task's cast; a native dialog at a provider that has it (Azure — SSML with a
    /// <c>voice</c> per line, Gemini — <c>multiSpeakerVoiceConfig</c> for two characters), otherwise line by line, concatenated losslessly
    /// (WAV/PCM).
    /// </summary>
    public static Task<TextToSpeechResponse> GetDialogAudioAsync(
        this ITextToSpeechClient client, IEnumerable<SpeechTurn> turns, ZiarnoTextToSpeechOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(turns);
        var copy = options?.Copy() ?? new ZiarnoTextToSpeechOptions();
        copy.Turns = [.. turns];
        return client.GetAudioAsync(string.Empty, copy, cancellationToken);
    }

    /// <summary>Synthesis cost according to the configured pricing (null — a model without pricing or a response not produced by Ziarno).</summary>
    public static decimal? GetCost(this TextToSpeechResponse response) =>
        Cost((response ?? throw new ArgumentNullException(nameof(response))).AdditionalProperties);

    /// <summary>Configuration alias of the model that recorded the audio (after a failover, the fallback).</summary>
    public static string? GetModelAlias(this TextToSpeechResponse response) =>
        Alias((response ?? throw new ArgumentNullException(nameof(response))).AdditionalProperties);

    /// <summary>Transcription cost according to the configured pricing (null — a model without pricing or a response not produced by Ziarno).</summary>
    public static decimal? GetCost(this SpeechToTextResponse response) =>
        Cost((response ?? throw new ArgumentNullException(nameof(response))).AdditionalProperties);

    /// <summary>Configuration alias of the model that recognized the speech (after a failover, the fallback).</summary>
    public static string? GetModelAlias(this SpeechToTextResponse response) =>
        Alias((response ?? throw new ArgumentNullException(nameof(response))).AdditionalProperties);

    /// <summary>Synthesis cost from a stream update (available in the final <c>AudioUpdated</c> update).</summary>
    public static decimal? GetCost(this TextToSpeechResponseUpdate update) =>
        Cost((update ?? throw new ArgumentNullException(nameof(update))).AdditionalProperties);

    /// <summary>Configuration alias of the model that recorded the synthesis stream update.</summary>
    public static string? GetModelAlias(this TextToSpeechResponseUpdate update) =>
        Alias((update ?? throw new ArgumentNullException(nameof(update))).AdditionalProperties);

    /// <summary>Chunk index (from 0) in sentence-by-sentence streaming synthesis (<see cref="ZiarnoTextToSpeechOptions.StreamBySentence"/>).</summary>
    public static int? GetChunkIndex(this TextToSpeechResponseUpdate update) =>
        IntProperty((update ?? throw new ArgumentNullException(nameof(update))).AdditionalProperties, ZiarnoKeys.SpeechChunkIndex);

    /// <summary>Total number of chunks in sentence-by-sentence streaming synthesis (<see cref="ZiarnoTextToSpeechOptions.StreamBySentence"/>).</summary>
    public static int? GetChunkCount(this TextToSpeechResponseUpdate update) =>
        IntProperty((update ?? throw new ArgumentNullException(nameof(update))).AdditionalProperties, ZiarnoKeys.SpeechChunkCount);

    private static decimal? Cost(AdditionalPropertiesDictionary? properties) =>
        properties?.TryGetValue(ZiarnoKeys.Cost, out var value) == true && value is decimal cost ? cost : null;

    private static string? Alias(AdditionalPropertiesDictionary? properties) =>
        properties?.TryGetValue(ZiarnoKeys.Model, out var value) == true ? value as string : null;

    private static int? IntProperty(AdditionalPropertiesDictionary? properties, string key) =>
        properties?.TryGetValue(key, out var value) == true && value is int n ? n : null;

    /// <summary>
    /// Audio from a synthesis response (the first <see cref="DataContent"/>), or an exception. When a stream with
    /// <see cref="ZiarnoTextToSpeechOptions.StreamBySentence"/> is aggregated, each chunk is a separate <see cref="DataContent"/>; to get all
    /// chunks use <c>response.Contents.OfType&lt;DataContent&gt;()</c>.
    /// </summary>
    public static DataContent GetAudio(this TextToSpeechResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return response.Contents.OfType<DataContent>().FirstOrDefault()
            ?? throw new InvalidOperationException("Ziarno: the synthesis response contains no audio.");
    }
}
