using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Ziarno;

/// <summary>How the browser connects to the provider.</summary>
public enum RealtimeBrowserTransport
{
    /// <summary>
    /// WebRTC (OpenAI, Azure OpenAI): the browser posts an SDP offer to <see cref="RealtimeClientSecret.ConnectUrl"/> with the headers
    /// <c>Authorization: Bearer &lt;token&gt;</c> and <c>Content-Type: application/sdp</c>, and the response is SDP; events use the
    /// <c>oai-events</c> data channel.
    /// </summary>
    WebRtc,

    /// <summary>
    /// Gemini Live WebSocket with the token in the address (<c>BidiGenerateContentConstrained?access_token=</c>): the first message is
    /// <see cref="RealtimeClientSecret.Setup"/>; the provider takes the configuration from the locked token in any case.
    /// </summary>
    GeminiWebSocket,
}

/// <summary>
/// Credentials for the browser (an ephemeral token) and everything it needs to connect. <see cref="Token"/> (and the Gemini address,
/// in which the token is a parameter) is a short-lived secret: pass it only to a signed-in user and do not log it.
/// </summary>
/// <param name="Token">Ephemeral token (OpenAI <c>ek_…</c>, Gemini <c>auth_tokens/…</c>).</param>
/// <param name="ExpiresAt">
/// Until when the token allows a conversation to be started (OpenAI). Gemini: until when messages may be sent in the conversation —
/// Ziarno sets it to the task's time limit (<c>MaxSessionSeconds</c>), so it is a hard time limit on the provider's side.
/// </param>
/// <param name="Transport">WebRTC or Gemini WebSocket.</param>
/// <param name="ConnectUrl">Where the browser connects (OpenAI: the SDP exchange address; Gemini: <c>wss://…</c> with the token).</param>
/// <param name="ModelAlias">Model alias from the configuration (after a possible failover).</param>
/// <param name="Provider">Provider name from the configuration.</param>
/// <param name="ModelId">The provider's model identifier.</param>
public sealed record RealtimeClientSecret(
    string Token,
    DateTimeOffset ExpiresAt,
    RealtimeBrowserTransport Transport,
    Uri ConnectUrl,
    string ModelAlias,
    string Provider,
    string ModelId)
{
    /// <summary>Gemini: the first message the browser sends after connecting (<c>{"setup":{"model":…}}</c>); OpenAI — null.</summary>
    public JsonObject? Setup { get; init; }

    /// <summary>Input audio format that the provider expects (for example <c>audio/pcm;rate=16000</c> for Gemini).</summary>
    public string? InputAudioMediaType { get; init; }

    /// <summary>Output audio format (for example <c>audio/pcm;rate=24000</c>).</summary>
    public string? OutputAudioMediaType { get; init; }

    /// <summary>
    /// Names of the tools declared to the model. A call arrives in the browser, which passes it on to the server — run it with
    /// <see cref="IZiarnoRealtimeBrowser.ExecuteToolAsync"/> and the same set of tools (a name outside the set is rejected).
    /// </summary>
    public IReadOnlyList<string> Tools { get; init; } = [];
}

/// <summary>
/// The provider's answer to the browser's SDP offer, exchanged by the server: the browser receives only <see cref="Sdp"/>,
/// never a token or key. <see cref="CallId"/> is used for the side channel and for hanging up.
/// </summary>
/// <param name="Sdp">SDP answer for <c>RTCPeerConnection.setRemoteDescription</c>.</param>
/// <param name="CallId">Call identifier (<c>rtc_…</c>, from the <c>Location</c> header).</param>
/// <param name="ModelAlias">Alias of the model on which the call was created.</param>
/// <param name="Provider">Provider name from the configuration.</param>
/// <param name="ModelId">The provider's model identifier.</param>
public sealed record RealtimeCallAnswer(string Sdp, string CallId, string ModelAlias, string Provider, string ModelId)
{
    /// <summary>Names of the tools declared to the model (run by the side channel or by <see cref="IZiarnoRealtimeBrowser.ExecuteToolAsync"/>).</summary>
    public IReadOnlyList<string> Tools { get; init; } = [];
}

/// <summary>Settings of the browser credentials.</summary>
public sealed class RealtimeBrowserOptions
{
    /// <summary>
    /// OpenAI: how long the token allows a connection to be started (10 s – 2 h, 60 s by default; the conversation continues after it
    /// expires). Gemini: not applicable — the task limit determines the conversation time.
    /// </summary>
    public TimeSpan? TokenLifetime { get; init; }

    /// <summary>
    /// Gemini: how long the token allows a session to be started (60 s by default). The token is single-use (<c>uses: 1</c>), so the provider
    /// rejects resumption with the same token ("Token has been used too many times", and after the window "new_session_expire_time deadline
    /// exceeded" — measured in November 2026); to resume, use a new token with <see cref="ResumeHandle"/>.
    /// </summary>
    public TimeSpan? NewSessionWindow { get; init; }

    /// <summary>
    /// Gemini: resumes a conversation after <c>goAway</c> or a lost connection — the handle from the last <c>sessionResumptionUpdate</c>
    /// goes into the locked <c>setup</c> of the new token, and the provider restores the conversation context. Null — a new conversation. The
    /// handle comes from the browser, so it is untrusted data: Ziarno checks only its form (up to 512 characters without spaces or control
    /// characters), and it has meaning only for the provider that issued it.
    /// </summary>
    public string? ResumeHandle { get; init; }

    /// <summary>
    /// Model (alias from the configuration) on which the resumed conversation was running — the handle works only there, so with
    /// <see cref="ResumeHandle"/> the token is created only on this model (no failover). Required together with <see cref="ResumeHandle"/>.
    /// </summary>
    public string? ResumeModel { get; init; }

    /// <summary>Longest resumption handle accepted from the browser (Gemini handles are a few dozen characters long).</summary>
    public const int MaxResumeHandleChars = 512;

    /// <summary>Whether the handle has an acceptable form: 1–512 ASCII characters without spaces or control characters.</summary>
    public static bool IsValidResumeHandle(string? handle) =>
        handle is { Length: > 0 and <= MaxResumeHandleChars } && handle.All(c => c is > ' ' and < (char)127);

    /// <summary>
    /// Stable end-user identifier for the provider (OpenAI <c>OpenAI-Safety-Identifier</c> — on abuse it helps avoid
    /// blocking the whole account). Ziarno sends a SHA-256 hash, so the application's identifier never leaves it.
    /// </summary>
    public string? SafetyIdentifier { get; init; }
}

/// <summary>Tool call that the browser received from the model and passed on to the server.</summary>
/// <param name="Name">Tool name from the model's call.</param>
/// <param name="Arguments">Arguments as JSON text (OpenAI <c>arguments</c>; Gemini <c>args</c>, serialized).</param>
/// <param name="CallId">Call identifier (OpenAI <c>call_id</c>, Gemini <c>id</c>) — returned with the result.</param>
public sealed record RealtimeToolCall(string Name, string? Arguments, string? CallId = null);

/// <summary>How a tool call from the browser ended.</summary>
public enum RealtimeToolStatus
{
    /// <summary>No status, for example a stored output without this field. Never returned by Ziarno.</summary>
    Unknown = 0,

    /// <summary>The tool ran; <see cref="RealtimeToolOutput.Output"/> is the result for the model.</summary>
    Executed = 1,

    /// <summary>The tool threw an exception or the arguments were invalid — <see cref="RealtimeToolOutput.Output"/> describes the error for the model.</summary>
    Failed = 2,

    /// <summary>The tool is not in the set declared to the model (for example the browser supplied its own) — nothing ran.</summary>
    Rejected = 3,
}

/// <summary>
/// Result for the browser, which sends <see cref="Output"/> back to the model (OpenAI: <c>conversation.item.create</c> with
/// <c>function_call_output</c> and <c>response.create</c>; Gemini: <c>toolResponse.functionResponses</c> with <c>id</c> and <c>name</c>).
/// </summary>
public sealed record RealtimeToolOutput(string? CallId, string Name, string Output, RealtimeToolStatus Status);

/// <summary>
/// Voice conversation in which the browser connects to the provider directly, with the task configuration from <c>Ziarno:Realtime:Tasks</c>
/// (model, voice, instructions, tools, VAD — the same builder as for server sessions). Three paths:
/// <list type="bullet">
/// <item><see cref="CreateClientSecretAsync"/> — an ephemeral token for the browser (OpenAI WebRTC, Gemini API); cost and tools
/// do not pass through the server (tools go through <see cref="ExecuteToolAsync"/>);</item>
/// <item><see cref="CreateCallAsync"/> — the server exchanges the browser's SDP (no token reaches the browser), and
/// <see cref="AttachAsync"/> attaches a side channel: tools on the server, cost in usage records, and time, cost and turn limits
/// that hang up the call (OpenAI, Azure);</item>
/// <item><see cref="ExecuteToolAsync"/> — runs a tool call passed on by the browser, only from the declared set.</item>
/// </list>
/// </summary>
[Experimental("MEAI001")]
public interface IZiarnoRealtimeBrowser
{
    /// <summary>
    /// Ephemeral token with the full task configuration. The task's models are tried in order (those whose provider does not issue
    /// tokens, for example Vertex, are skipped); if a provider refuses, the next model is tried. OpenAI: the configuration in the token is a
    /// starting point that the browser can change with <c>session.update</c> (it is locked only with a server-side SDP exchange). Gemini: the
    /// configuration is locked in the token.
    /// </summary>
    Task<RealtimeClientSecret> CreateClientSecretAsync(RealtimeSessionOptions? options = null, RealtimeBrowserOptions? browser = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Server-side SDP exchange (<c>POST /v1/realtime/calls</c> with the offer and the task configuration): the browser receives only the
    /// SDP answer. Call <see cref="AttachAsync"/> next — otherwise nothing runs the tools or counts the cost.
    /// </summary>
    Task<RealtimeCallAnswer> CreateCallAsync(string offerSdp, RealtimeSessionOptions? options = null, RealtimeBrowserOptions? browser = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Side channel: a Ziarno session attached to the browser's call — the same tools (the MEAI loop with <see cref="Tools.Toolbox"/>),
    /// usage records, budget and limits as a server session. The application reads events from <c>GetStreamingResponseAsync</c> (they must
    /// be read — otherwise the tools do not run). The end of the session (a limit or <c>DisposeAsync</c>) hangs up the browser.
    /// </summary>
    /// <param name="call">Call returned by <see cref="CreateCallAsync"/>.</param>
    /// <param name="options">Tools and instructions from code (the same as in the SDP exchange — the configuration is sent again).</param>
    /// <param name="cancellationToken">Cancels attaching.</param>
    Task<IRealtimeClientSession> AttachAsync(RealtimeCallAnswer call, RealtimeSessionOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Hangs up the browser's call (for example on sign-out or when time runs out in the application).</summary>
    Task HangupAsync(RealtimeCallAnswer call, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs a tool call passed on by the browser — only from <paramref name="tools"/> (the set that the server declared to the
    /// model, for example <c>toolbox.For(new ToolContext(tenant, user, mode))</c>: write modes, auditing and context as in chat). A name outside
    /// the set → <see cref="RealtimeToolStatus.Rejected"/> without running anything; a tool that requires approval (<c>Suggest</c> mode) does not
    /// run, and the model is asked to have it approved in the application (as in a server session).
    /// </summary>
    Task<RealtimeToolOutput> ExecuteToolAsync(RealtimeToolCall call, IEnumerable<AITool> tools, CancellationToken cancellationToken = default);
}
