using Microsoft.Extensions.AI;

namespace Ziarno.Providers;

/// <summary>
/// What a synthesis provider can do — Ziarno uses it to choose how to record a dialog and to validate the configuration at startup.
/// </summary>
/// <param name="Formats">Output formats (<c>wav</c>, <c>pcm</c>, <c>mp3</c>, <c>opus</c>).</param>
/// <param name="MinDialogSpeakers">Minimum number of speakers in a native dialog (Gemini: exactly 2); 0 — no native dialog.</param>
/// <param name="MaxDialogSpeakers">Maximum number of speakers in a native dialog (Azure SSML — no limit).</param>
/// <param name="Ssml">Whether it accepts an SSML document (<see cref="ZiarnoTextToSpeechOptions.Ssml"/>).</param>
/// <param name="MaxCharactersPerRequest">Maximum number of characters in one request (a longer dialog is split into parts); null — no limit.</param>
/// <param name="MaxTurnsPerRequest">Maximum number of lines in one native dialog request (Azure: <c>voice</c> elements); null — no limit.</param>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed record SpeechCapabilities(
    IReadOnlyCollection<string> Formats,
    int MinDialogSpeakers = 0,
    int MaxDialogSpeakers = 0,
    bool Ssml = false,
    int? MaxCharactersPerRequest = null,
    int? MaxTurnsPerRequest = null)
{
    /// <summary>Whether a dialog with <paramref name="speakers"/> speakers can be sent as a single native dialog request.</summary>
    public bool SupportsDialog(int speakers) => MaxDialogSpeakers > 0 && speakers >= Math.Max(MinDialogSpeakers, 2) && speakers <= MaxDialogSpeakers;
}

/// <summary>
/// The provider's native dialog: Azure — SSML with a <c>voice</c> element per line, Gemini — <c>multiSpeakerVoiceConfig</c>.
/// The provider's synthesis client returns it through <c>GetService(typeof(IDialogTextToSpeechClient))</c>. Ziarno calls it with the lines
/// of one part (limits from <see cref="SpeechCapabilities"/>) and the provider's voices in <see cref="ZiarnoTextToSpeechOptions.SpeakerVoices"/>;
/// audio is returned as PCM/WAV (<see cref="DataContent"/>), usage in <see cref="TextToSpeechResponse.Usage"/>.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental("MEAI001")]
public interface IDialogTextToSpeechClient
{
    Task<TextToSpeechResponse> GetDialogAudioAsync(
        IReadOnlyList<SpeechTurn> turns, ZiarnoTextToSpeechOptions options, CancellationToken cancellationToken);
}
