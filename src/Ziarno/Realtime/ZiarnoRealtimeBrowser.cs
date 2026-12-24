using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Ziarno.Budgets;
using Ziarno.Pipeline;
using Ziarno.Providers;

namespace Ziarno;

/// <summary>
/// A browser that connects to the provider directly: ephemeral tokens and SDP exchange with the task configuration (the same
/// <see cref="RealtimeCatalog.Merge"/> as server sessions), failover between the task's models when a credential is issued, the sideband
/// channel through the regular <c>ai.Realtime</c> pipeline, and execution of tools forwarded by the browser.
/// </summary>
internal sealed partial class ZiarnoRealtimeBrowser(
    RealtimeTaskRoute route,
    Func<string, bool> supportsBrowser,
    Func<string, IRealtimeBrowserProvider> provider,
    IRealtimeClient realtime,
    ModelHealth health,
    IReadOnlyDictionary<string, string> missingCredentials,
    ILlmBudget? budget,
    BudgetSubject? defaultPayer,
    bool requirePayer,
    TimeSpan connectTimeout,
    bool detailedErrors,
    ILogger logger) : IZiarnoRealtimeBrowser
{
    /// <summary>Longest tool arguments accepted from the browser (untrusted data; without a limit the parser could receive megabytes).</summary>
    internal const int MaxToolArgumentsChars = 64 * 1024;

    private static readonly TimeSpan DefaultTokenLifetime = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DefaultNewSessionWindow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DefaultSessionLifetime = TimeSpan.FromMinutes(30);

    public Task<RealtimeClientSecret> CreateClientSecretAsync(
        RealtimeSessionOptions? options = null, RealtimeBrowserOptions? browser = null, CancellationToken cancellationToken = default) =>
        OnFirstWorkingModelAsync(
            "browser token",
            options,
            browser,
            async (broker, request, token) =>
            {
                var secret = await broker.CreateClientSecretAsync(request, token).ConfigureAwait(false);
                return secret with { Tools = ToolNames(request.Options) };
            },
            cancellationToken);

    public Task<RealtimeCallAnswer> CreateCallAsync(
        string offerSdp, RealtimeSessionOptions? options = null, RealtimeBrowserOptions? browser = null, CancellationToken cancellationToken = default)
    {
        if (browser?.ResumeHandle is not null)
        {
            throw new ArgumentException("Ziarno: resuming with a handle applies only to a Gemini token — an SDP exchange always starts a new conversation.", nameof(browser));
        }

        if (!IsSdpOffer(offerSdp))
        {
            throw new ArgumentException("Ziarno: the SDP offer from the browser is empty, too long or does not start with 'v=0'.", nameof(offerSdp));
        }

        return OnFirstWorkingModelAsync(
            "SDP exchange",
            options,
            browser,
            async (broker, request, token) =>
            {
                var answer = await broker.CreateCallAsync(request, offerSdp, token).ConfigureAwait(false);
                return answer with { Tools = ToolNames(request.Options) };
            },
            cancellationToken);
    }

    public async Task<IRealtimeClientSession> AttachAsync(RealtimeCallAnswer call, RealtimeSessionOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        try
        {
            return await realtime.CreateSessionAsync(RealtimeCatalog.WithCall(options, call.CallId, call.ModelAlias), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not LlmException { Kind: not LlmErrorKind.BudgetExceeded })
        {
            // Refused before the side channel was opened (budget, missing payer), so nothing hangs up the call that the browser already has:
            // it would go on without tools, cost tracking and limits. A connection error is handled by the closing session itself.
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await HangupAsync(call, limit.Token).ConfigureAwait(false);
            }
            catch (Exception failure) when (failure is LlmException or OperationCanceledException or HttpRequestException or InvalidOperationException)
            {
                LogHangupFailed(logger, route.Task, call.ModelAlias, failure.GetType().Name);
            }

            throw;
        }
    }

    public async Task HangupAsync(RealtimeCallAnswer call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        var candidate = route.Candidates.FirstOrDefault(c => string.Equals(c.ModelAlias, call.ModelAlias, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Ziarno: model '{call.ModelAlias}' does not belong to voice task '{route.Task}'.");
        await provider(candidate.Provider).HangupCallAsync(call.CallId, candidate.ModelId, cancellationToken).ConfigureAwait(false);
        LogHangup(logger, route.Task, candidate.ModelAlias, call.CallId);
    }

    public async Task<RealtimeToolOutput> ExecuteToolAsync(RealtimeToolCall call, IEnumerable<AITool> tools, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(tools);

        // The same set the model received: tools that require approval (Suggest mode) are replaced with a request for approval.
        var function = IsToolName(call.Name)
            ? (RealtimeCatalog.VoiceTools(tools) ?? []).OfType<AIFunction>().FirstOrDefault(f => string.Equals(f.Name, call.Name, StringComparison.Ordinal))
            : null;
        if (function is null)
        {
            // The browser is untrusted: a name outside the declared set is an attempt to call something the model was not given.
            // The name is not returned in the result (it would enter the conversation with the model); it is logged only when valid (no forged entries).
            LogToolRejected(logger, route.Task, IsToolName(call.Name) ? call.Name : "(invalid name)");
            return new RealtimeToolOutput(call.CallId, call.Name, (ZiarnoTexts.Polish
                ? "To narzędzie nie jest dostępne w tej rozmowie."
                : "This tool is not available in this conversation."), RealtimeToolStatus.Rejected);
        }

        if (call.Arguments is { Length: > MaxToolArgumentsChars })
        {
            return new RealtimeToolOutput(call.CallId, call.Name, (ZiarnoTexts.Polish
                ? "Argumenty narzędzia są za długie."
                : "The tool arguments are too long."), RealtimeToolStatus.Failed);
        }

        var read = ZiarnoJson.CreateFunctionCall(call.CallId ?? "", call.Name, call.Arguments);
        if (read.Exception is not null)
        {
            return new RealtimeToolOutput(call.CallId, call.Name, (ZiarnoTexts.Polish
                ? "Argumenty narzędzia nie są poprawnym obiektem JSON."
                : "The tool arguments are not a valid JSON object."), RealtimeToolStatus.Failed);
        }

        if (Tools.ToolArguments.Refusal(function, read, detailedErrors) is { } refusal)
        {
            return new RealtimeToolOutput(call.CallId, call.Name, refusal, RealtimeToolStatus.Failed);
        }

        try
        {
            var result = await function.InvokeAsync(new AIFunctionArguments(read.Arguments), cancellationToken).ConfigureAwait(false);
            return new RealtimeToolOutput(call.CallId, call.Name, ZiarnoJson.ToolResultToString(result), RealtimeToolStatus.Executed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogToolFailed(logger, route.Task, call.Name, LoggedException.From(ex));
            var output = detailedErrors ? (ZiarnoTexts.Polish ? $"Błąd narzędzia: {ex.Message}" : $"Tool error: {ex.Message}") : (ZiarnoTexts.Polish
                ? "Narzędzie zakończyło się błędem."
                : "The tool failed with an error.");
            return new RealtimeToolOutput(call.CallId, call.Name, output, RealtimeToolStatus.Failed);
        }
    }

    /// <summary>
    /// First model of the task whose provider issues credentials to the browser: the order is the same as in chat (models skipped by the
    /// circuit breaker go last); a refusal or no answer within <c>Realtime:ConnectTimeoutSeconds</c> → the next one. The tenant's budget is
    /// checked before issuing: a tenant over its limit does not get a token.
    /// </summary>
    private async Task<T> OnFirstWorkingModelAsync<T>(
        string what,
        RealtimeSessionOptions? options,
        RealtimeBrowserOptions? browser,
        Func<IRealtimeBrowserProvider, RealtimeBrowserRequest, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        var candidates = route.Candidates.Where(c => supportsBrowser(c.Provider)).ToList();
        var resume = browser?.ResumeHandle;
        if (resume is not null)
        {
            // A handle from the browser (untrusted data) works only at the model that issued it, so there is no failover.
            if (!RealtimeBrowserOptions.IsValidResumeHandle(resume))
            {
                throw new ArgumentException("Ziarno: invalid resumption handle (1–512 characters without spaces and control characters).", nameof(browser));
            }

            // Without the model, a resumption could reach a different model than the one that issued the handle (failover), so it is required.
            var alias = browser!.ResumeModel
                ?? throw new ArgumentException("Ziarno: resuming requires the model on which the conversation was running (RealtimeBrowserOptions.ResumeModel).", nameof(browser));
            candidates = [.. candidates.Where(c => string.Equals(c.ModelAlias, alias, StringComparison.OrdinalIgnoreCase))];
            if (candidates.Count == 0)
            {
                throw new ArgumentException($"Ziarno: model '{alias}' does not belong to voice task '{route.Task}' or does not issue tokens.", nameof(browser));
            }
        }

        if (candidates.Count == 0)
        {
            throw new InvalidOperationException(
                $"Ziarno: no model of voice task '{route.Task}' has a provider that issues credentials for the browser " +
                "(OpenAI, Azure OpenAI, Gemini API — Vertex does not issue ephemeral tokens). Add such a model to Fallback or use a server session.");
        }

        var configured = candidates.Where(c => !missingCredentials.ContainsKey(c.Provider)).ToList();
        if (configured.Count == 0)
        {
            throw new LlmException(
                LlmErrorKind.Unauthorized,
                $"Ziarno: voice task '{route.Task}' has no model with provider credentials for the browser ({missingCredentials[candidates[0].Provider]}).",
                candidates[0].Provider,
                candidates[0].ModelId)
            {
                ModelAlias = candidates[0].ModelAlias,
            };
        }

        var payer = LlmBudget.Subject ?? defaultPayer;
        var order = health.Order(configured, static c => c.ModelAlias);
        LlmException? last = null;
        NotSupportedException? unsupported = null;
        foreach (var candidate in order)
        {
            var request = new RealtimeBrowserRequest(
                candidate,
                RealtimeCatalog.Merge(route, candidate, options),
                Clamp(browser?.TokenLifetime ?? DefaultTokenLifetime, TimeSpan.FromSeconds(10), TimeSpan.FromHours(2)),
                route.MaxSessionSeconds > 0 ? TimeSpan.FromSeconds(route.MaxSessionSeconds) : DefaultSessionLifetime,
                Clamp(browser?.NewSessionWindow ?? DefaultNewSessionWindow, TimeSpan.FromSeconds(10), TimeSpan.FromHours(1)),
                browser?.SafetyIdentifier is { Length: > 0 } user ? Hash(user) : null)
            { ResumeHandle = resume };

            if (route.MaxSessionCost is not null)
            {
                BudgetGuard.VoiceCurrency(route.Task, candidate);   // the limit adds the costs also without a budget
            }

            // The reservation checks the budget before the credentials are issued; the side channel settles the cost, so it is released here.
            var reservation = budget is null ? null : await BudgetGuard.ReserveVoiceAsync(
                budget, payer, requirePayer, "Browser voice session", route.Task, candidate, cancellationToken).ConfigureAwait(false);
            try
            {
                using var timeout = new CancellationTokenSource(connectTimeout);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
                var result = await action(provider(candidate.Provider), request, linked.Token).ConfigureAwait(false);
                health.Success(candidate.ModelAlias);
                LogIssued(logger, route.Task, candidate.ModelAlias, what);
                return result;
            }
            catch (NotSupportedException ex)
            {
                // The provider does not support this path (e.g. Gemini without WebRTC). This is not a model failure, so the circuit breaker is unchanged.
                unsupported = ex;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                && ex is LlmException or OperationCanceledException
                && ex is not LlmException { Kind: LlmErrorKind.BudgetExceeded, ProviderCode: LlmException.TransportAttemptLimitCode }
                && ex is not LlmException { Kind: LlmErrorKind.InvalidRequest, ProviderCode: LlmException.PrivateNetworkBlockedCode })
            {
                var failure = ex as LlmException ?? new LlmException(
                    LlmErrorKind.Timeout,
                    $"{candidate.Provider} ({candidate.ModelId}): {what} — no answer within {connectTimeout.TotalSeconds:0} s.",
                    candidate.Provider,
                    candidate.ModelId,
                    innerException: ex);
                failure.FillModel(candidate.ModelAlias, candidate.Provider, candidate.ModelId);   // the error names the model
                // A rejected request (400) can be caused by data from the browser (the SDP offer). It is recorded in the model state, but does not
                // open the circuit breaker: one user's invalid offer must not disable the model for everyone.
                health.Failure(candidate.ModelAlias, failure, breaker: failure.Kind != LlmErrorKind.InvalidRequest);
                LogFailed(logger, route.Task, candidate.ModelAlias, what, failure.Kind, failure.Message);
                last = failure;
            }
            finally
            {
                if (reservation is not null)
                {
                    await BudgetGuard.SettleAsync(budget!, reservation, 0m, logger).ConfigureAwait(false);
                }
            }
        }

        if (last is not null)
        {
            throw last;
        }

        // Resuming at a provider without resumption (OpenAI) is an invalid browser request, not a server configuration error.
        if (resume is not null)
        {
            throw new ArgumentException($"Ziarno: the model of voice task '{route.Task}' does not resume conversations with a handle.", nameof(browser), unsupported);
        }

        throw new InvalidOperationException($"Ziarno: voice task '{route.Task}' — {what} is not supported by the providers of its models.", unsupported);
    }

    /// <summary>Tool name as at the providers: 1–128 characters from letters, digits, "_", "-" and ".".</summary>
    internal static bool IsToolName(string? name) =>
        name is { Length: > 0 and <= 128 } && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    private static IReadOnlyList<string> ToolNames(RealtimeSessionOptions options) =>
        [.. (options.Tools ?? []).OfType<AIFunctionDeclaration>().Select(t => t.Name).Where(name => RealtimeCatalog.Allows(options.ToolMode, name))];

    private static TimeSpan Clamp(TimeSpan value, TimeSpan min, TimeSpan max) => value < min ? min : value > max ? max : value;

    /// <summary>SHA-256 of the user identifier (hex): the provider gets a stable pseudonym, not the application's identifier.</summary>
    internal static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>
    /// SDP offer from the browser: first line "v=0", at least one media section ("m="), no control characters except line endings, at most
    /// 64 KB. Garbage is not sent to the provider (and does not run through the task's models one by one).
    /// </summary>
    internal static bool IsSdpOffer(string? sdp) =>
        !string.IsNullOrWhiteSpace(sdp)
        && sdp.Length <= 64 * 1024
        && (sdp.StartsWith("v=0\r\n", StringComparison.Ordinal) || sdp.StartsWith("v=0\n", StringComparison.Ordinal))
        && sdp.Contains("\nm=", StringComparison.Ordinal)
        && !sdp.Any(c => char.IsControl(c) && c is not '\r' and not '\n' and not '\t');

    [LoggerMessage(Level = LogLevel.Information, Message = "Realtime {Task} → {Model}: {What} — ready")]
    private static partial void LogIssued(ILogger logger, string task, string model, string what);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Realtime {Task} → {Model}: {What} failed ({Kind}: {Error}) — trying the next model")]
    private static partial void LogFailed(ILogger logger, string task, string model, string what, LlmErrorKind kind, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Realtime {Task} → {Model}: call {CallId} hung up by the application")]
    private static partial void LogHangup(ILogger logger, string task, string model, string callId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Realtime {Task} → {Model}: the call without a side channel could not be hung up ({Error})")]
    private static partial void LogHangupFailed(ILogger logger, string task, string model, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Realtime {Task}: the browser forwarded a call to unknown tool '{Tool}' — rejected")]
    private static partial void LogToolRejected(ILogger logger, string task, string tool);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Realtime {Task}: tool {Tool} from the browser failed with an error")]
    private static partial void LogToolFailed(ILogger logger, string task, string tool, LoggedException exception);
}
