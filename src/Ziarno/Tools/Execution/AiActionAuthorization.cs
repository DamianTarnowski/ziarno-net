using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Ziarno.Audit;

namespace Ziarno.Tools.Execution;

/// <summary>Signing and execution of an action version, with the policy checked again in the executor.</summary>
[Experimental(ZiarnoDiagnostics.ToolJournal)]
public sealed class AiActionAuthorization
{
    private readonly byte[] _key;
    private readonly TimeProvider _clock;
    private readonly ILogger? _logger;

    /// <summary>
    /// The trusted application computes the review for the current bytes and rules. It reads the version released by the operator from a durable registry.
    /// </summary>
    public Func<AiActionEnvelope, CancellationToken, ValueTask<(ConfidentialActionReview? Review, string? ReleasedVersion)>>? DisclosurePolicy
    { private get; init; }

    public AiActionAuthorization(ReadOnlySpan<byte> key, TimeProvider? clock = null, ILogger? logger = null)
    {
        if (key.Length is < 32 or > 128)
            throw new ArgumentException("The approval key must be 32 to 128 bytes long.", nameof(key));
        _key = key.ToArray();
        _clock = clock ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>
    /// Issues evidence for the exact version of an action. The application passes only authenticated approvers.
    /// In automatic mode the evidence records the selected policy and contains no individual approvals.
    /// </summary>
    public async Task<string> IssueAsync(AiActionEnvelope action, AiActionPolicy policy, IReadOnlyList<string> approvers,
        DateTimeOffset expires, AiAuditContext issuer, IAiAuditSink audit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(approvers);
        ArgumentNullException.ThrowIfNull(issuer);
        ArgumentNullException.ThrowIfNull(audit);
        try
        {
            if (issuer.Tenant != action.Tenant || issuer.Scope != action.Scope || !AiAuditContext.IsLabel(issuer.User)
                || policy.Mode == ToolWriteMode.Suggest && !approvers.Contains(issuer.User!, StringComparer.Ordinal))
                throw Denied();
            await DemandDisclosureAsync(action, issuer, audit, cancellationToken).ConfigureAwait(false);
            var (token, consentId, verified) = Issue(action, policy, approvers, expires);
            await audit.RecordAsync(AiAuditEvent.ActionConsentIssued(issuer, action.Sha256, consentId, policy, verified), cancellationToken)
                .ConfigureAwait(false);
            return token;
        }
        catch (UnauthorizedAccessException error) when (error is not DisclosureDeniedException)
        {
            await audit.RecordAsync(AiAuditEvent.AccessDenied(issuer, AuditJsonWriter.Constant("ai-approval"), "approval_denied"), cancellationToken)
                .ConfigureAwait(false);
            throw;
        }
    }

    private (string Token, string ConsentId, string[] Approvers) Issue(AiActionEnvelope action, AiActionPolicy policy,
        IReadOnlyList<string> approvers, DateTimeOffset expires)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(approvers);
        if (approvers.Count > 8) throw Denied();
        var ordered = approvers.Order(StringComparer.Ordinal).ToArray();
        foreach (var actor in ordered) ExecutionValues.Metadata(actor, nameof(approvers), 200);
        ExecutionValues.Metadata(policy.Version, nameof(policy), 100);
        var now = _clock.GetUtcNow();
        if (expires <= now || !CorrectApprovers(action, policy, ordered)) throw Denied();

        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteNumber("format", 1);
            json.WriteString("action", action.Sha256);
            json.WriteString("policy", policy.Version);
            json.WriteNumber("mode", (int)policy.Mode);
            json.WriteBoolean("two", policy.TwoApprovers);
            json.WriteBoolean("independent", policy.ProhibitSelfApproval);
            json.WriteNumber("issued", now.ToUnixTimeMilliseconds());
            json.WriteNumber("expires", expires.ToUnixTimeMilliseconds());
            json.WriteStartArray("approvers");
            foreach (var actor in ordered) json.WriteStringValue(actor);
            json.WriteEndArray();
            json.WriteEndObject();
        }
        var payload = buffer.WrittenSpan;
        var token = Convert.ToBase64String(payload) + "." + Convert.ToBase64String(HMACSHA256.HashData(_key, payload));
        return (token, ConsentId(payload), ordered);
    }

    /// <summary>
    /// Checks the consent and the confidentiality hold when writing to a queue.
    /// The application reads the operator's current decision in the same transaction in which it saves the work.
    /// </summary>
    public async Task AuthorizeQueueAsync(AiActionEnvelope action, string token, AiAuditContext actor, IAiAuditSink audit,
        Func<CancellationToken, ValueTask<AiActionPolicy>> currentPolicy, Func<string, CancellationToken, ValueTask<bool>> canApprove,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(currentPolicy);
        ArgumentNullException.ThrowIfNull(canApprove);
        try
        {
            RequireActor(action, actor);
            await DemandDisclosureAsync(action, actor, audit, cancellationToken).ConfigureAwait(false);
            await VerifyAsync(action, Read(token), currentPolicy, canApprove, cancellationToken).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException error) when (error is not DisclosureDeniedException)
        {
            await audit.RecordAsync(AiAuditEvent.AccessDenied(actor, AuditJsonWriter.Constant("ai-queueing"), "approval_denied"), cancellationToken)
                .ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Executes a verified version at most once. The executor computes the version from the actual bytes before using the evidence.
    /// The resolver reads the current policy for the action and the current roles of the approvers. A retry after an uncertain
    /// result relies only on reading the state at the recipient by the idempotency key.
    /// </summary>
    public async Task<ToolStoredResult> ExecuteAsync(AiActionEnvelope action, string token, IToolExecutionJournal journal,
        AiAuditContext executor, IAiAuditSink audit, Func<CancellationToken, ValueTask<AiActionPolicy>> currentPolicy,
        Func<string, CancellationToken, ValueTask<bool>> canApprove,
        Func<string, CancellationToken, Task<ToolStoredResult>> effect,
        Func<string, CancellationToken, Task<ToolStoredResult?>>? lookupCompleted = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(currentPolicy);
        ArgumentNullException.ThrowIfNull(canApprove);
        ArgumentNullException.ThrowIfNull(effect);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(executor);

        Consent consent;
        try
        {
            RequireActor(action, executor);
            await DemandDisclosureAsync(action, executor, audit, cancellationToken).ConfigureAwait(false);
            consent = Read(token);
            await VerifyAsync(action, consent, currentPolicy, canApprove, cancellationToken).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException error) when (error is not DisclosureDeniedException)
        {
            await audit.RecordAsync(AiAuditEvent.AccessDenied(executor, AuditJsonWriter.Constant("ai-execution"), "approval_denied"), CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }
        var request = Execution(action);
        var claim = await JournaledAIFunction.ClaimNewAsync(journal, request, TimeSpan.FromMinutes(2), cancellationToken, _clock).ConfigureAwait(false);
        if (!claim.Snapshot.Request.HasSameIdentity(request)) throw new ToolExecutionException(ToolExecutionErrorKind.Conflict);
        if (claim.Action == ToolExecutionAction.Replay)
            return claim.Snapshot.ExecuteResult ?? throw new ToolExecutionException(ToolExecutionErrorKind.ResultUnavailable);
        if (claim.Action == ToolExecutionAction.Recover)
            return await SettleClaimAsync(journal, request, claim, lookupCompleted, cancellationToken).ConfigureAwait(false);
        if (claim.Action != ToolExecutionAction.Execute || claim.Fence is not { } fence || fence == Guid.Empty)
            throw new ToolExecutionException(claim.BlockReason ?? ToolExecutionErrorKind.Uncertain);

        var failure = ToolExecutionFailure.PolicyChanged;
        var started = false;
        try
        {
            await DemandDisclosureAsync(action, executor, audit, cancellationToken).ConfigureAwait(false);
            await VerifyAsync(action, consent, currentPolicy, canApprove, cancellationToken).ConfigureAwait(false);
            failure = ToolExecutionFailure.PersistenceFailure;
            await audit.RecordAsync(AiAuditEvent.ActionAuthorized(executor, action.Sha256, consent.Id, consent.Policy, consent.Approvers),
                cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            failure = ToolExecutionFailure.Thrown;
            started = true;
            var value = await effect(claim.Snapshot.IdempotencyKey, cancellationToken).ConfigureAwait(false);
            failure = ToolExecutionFailure.PersistenceFailure;
            await journal.CompleteAsync(action.Tenant, request.ExecutionId, fence, value, CancellationToken.None).ConfigureAwait(false);
            return value;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // An action that has not started leaves the journal: after a short failure of the audit or of the policy the same consent allows it again.
            if (started || !await TryReleaseAsync(journal, request, fence).ConfigureAwait(false))
                await MarkUncertainAsync(journal, request, fence, error is DisclosureDeniedException ? ToolExecutionFailure.DisclosureBlocked : failure)
                    .ConfigureAwait(false);
            // The same exception from the effect (a refused file, a service) is not a refusal of the approval.
            if (failure == ToolExecutionFailure.PolicyChanged && error is UnauthorizedAccessException and not DisclosureDeniedException)
                await audit.RecordAsync(AiAuditEvent.AccessDenied(executor, AuditJsonWriter.Constant("ai-execution"), "approval_denied"), CancellationToken.None)
                    .ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Reconciles an existing action by a read-only lookup at the recipient. Requires the operator's current permission
    /// and the original evidence assigned to the version. The result can be reconciled after the consent to execute has expired.
    /// </summary>
    public async Task<ToolStoredResult> ReconcileAsync(AiActionEnvelope action, string originalToken, IExistingToolExecutionJournal journal,
        AiAuditContext actor, IAiAuditSink audit, Func<AiAuditContext, CancellationToken, ValueTask<bool>> canReconcile,
        Func<string, CancellationToken, Task<ToolStoredResult?>> lookupCompleted, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(canReconcile);
        ArgumentNullException.ThrowIfNull(lookupCompleted);
        Consent consent;
        try
        {
            RequireActor(action, actor);
            consent = Read(originalToken);
            if (consent.Action != action.Sha256 || !await canReconcile(actor, cancellationToken).ConfigureAwait(false))
                throw Denied();
        }
        catch (UnauthorizedAccessException)
        {
            await audit.RecordAsync(AiAuditEvent.AccessDenied(actor, AuditJsonWriter.Constant("ai-reconciliation"), "reconciliation_denied"), CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }

        var request = Execution(action);
        var claim = await JournaledAIFunction.ClaimExistingAsync(journal, request, TimeSpan.FromMinutes(2), cancellationToken, _clock).ConfigureAwait(false)
            ?? throw new ToolExecutionException(ToolExecutionErrorKind.NotFound);
        if (!claim.Snapshot.Request.HasSameIdentity(request)) throw new ToolExecutionException(ToolExecutionErrorKind.Conflict);
        var result = claim.Action == ToolExecutionAction.Replay
            ? claim.Snapshot.ExecuteResult ?? throw new ToolExecutionException(ToolExecutionErrorKind.ResultUnavailable)
            : await SettleClaimAsync(journal, request, claim, lookupCompleted, cancellationToken).ConfigureAwait(false);
        await audit.RecordAsync(AiAuditEvent.ActionReconciled(actor, action.Sha256, consent.Id, consent.Policy, consent.Approvers),
            CancellationToken.None).ConfigureAwait(false);
        return result;
    }

    private async Task<ToolStoredResult> SettleClaimAsync(IToolExecutionJournal journal, ToolExecutionRequest request,
        ToolExecutionClaim claim, Func<string, CancellationToken, Task<ToolStoredResult?>>? lookupCompleted, CancellationToken ct)
    {
        if (claim.Action != ToolExecutionAction.Recover || claim.Fence is not { } fence || fence == Guid.Empty)
            throw new ToolExecutionException(claim.BlockReason ?? ToolExecutionErrorKind.Uncertain);

        var failure = ToolExecutionFailure.RecoveryUnknown;
        try
        {
            var result = lookupCompleted is null ? null : await lookupCompleted(claim.Snapshot.IdempotencyKey, ct).ConfigureAwait(false);
            if (result is null)
                throw new ToolExecutionException(ToolExecutionErrorKind.Uncertain);

            failure = ToolExecutionFailure.PersistenceFailure;
            await journal.CompleteAsync(request.Tenant, request.ExecutionId, fence, result, CancellationToken.None).ConfigureAwait(false);
            return result;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await MarkUncertainAsync(journal, request, fence, failure).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Withdraws a step whose action has not started. False when the journal still has it.</summary>
    private async Task<bool> TryReleaseAsync(IToolExecutionJournal journal, ToolExecutionRequest request, Guid fence)
    {
        try
        {
            return await journal.ReleaseAsync(request.Tenant, request.ExecutionId, fence, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _logger?.LogWarning(LoggedException.From(error), "The AI action {ExecutionId}, which did not start, could not be withdrawn from the journal.", request.ExecutionId);
            return false;
        }
    }

    private async Task MarkUncertainAsync(IToolExecutionJournal journal, ToolExecutionRequest request, Guid fence, ToolExecutionFailure failure)
    {
        try
        {
            await journal.MarkUncertainAsync(request.Tenant, request.ExecutionId, fence, failure, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _logger?.LogWarning(LoggedException.From(error), "The state of AI action {ExecutionId} was not saved.", request.ExecutionId);
        }
    }

    private static ToolExecutionRequest Execution(AiActionEnvelope action) =>
        new(action.Tenant, action.ExecutionId, action.Author, action.Operation, action.Version, action.Sha256, TimeSpan.FromDays(7))
        { AiOperation = AiOperationScope.Current };

    private static void RequireActor(AiActionEnvelope action, AiAuditContext actor)
    {
        if (actor.Tenant != action.Tenant || actor.Scope != action.Scope || !AiAuditContext.IsLabel(actor.User))
            throw Denied();
    }

    private async ValueTask DemandDisclosureAsync(AiActionEnvelope action, AiAuditContext actor, IAiAuditSink audit, CancellationToken ct)
    {
        if (DisclosurePolicy is not { } policy) return;
        try
        {
            var (review, allowed) = await policy(action, ct).ConfigureAwait(false);
            if (review is not null && review.ActionSha256 == action.Sha256 && review.CanRelease(allowed))
                return;
        }
        catch (ArgumentException)
        {
            // The data passed for checking does not match the action version.
        }

        await audit.RecordAsync(AiAuditEvent.AccessDenied(actor, AuditJsonWriter.Constant("content-review"), "confidentiality_pending"), CancellationToken.None)
            .ConfigureAwait(false);
        throw new DisclosureDeniedException();
    }

    /// <summary>Milliseconds by which the clock of the server that issued a consent may be ahead of the one that checks it.</summary>
    private const long ClockDifference = 60_000;

    private async Task VerifyAsync(AiActionEnvelope action, Consent consent, Func<CancellationToken, ValueTask<AiActionPolicy>> currentPolicy,
        Func<string, CancellationToken, ValueTask<bool>> canApprove, CancellationToken ct)
    {
        var policy = await currentPolicy(ct).ConfigureAwait(false);
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        if (consent.Action != action.Sha256 || consent.Issued > now + ClockDifference || consent.Expires <= now
            || consent.Policy != policy || !CorrectApprovers(action, policy, consent.Approvers))
            throw Denied();
        foreach (var actor in consent.Approvers)
            if (!await canApprove(actor, ct).ConfigureAwait(false)) throw Denied();
    }

    private static bool CorrectApprovers(AiActionEnvelope action, AiActionPolicy policy, IReadOnlyList<string> approvers) =>
        policy.Mode switch
        {
            ToolWriteMode.AutoExecute => !policy.TwoApprovers && approvers.Count == 0,
            ToolWriteMode.Suggest => approvers.Count >= (policy.TwoApprovers ? 2 : 1)
                && approvers.Distinct(StringComparer.Ordinal).Count() == approvers.Count
                && (!policy.ProhibitSelfApproval || !approvers.Contains(action.Author, StringComparer.Ordinal)),
            _ => false,
        };

    // Room for everything Issue accepts: 8 approvers of 200 characters and a policy version of 100, all as \uXXXX escapes, in Base64.
    private const int MaxTokenLength = 16_384;

    private Consent Read(string token)
    {
        if (token is not { Length: > 0 and <= MaxTokenLength }) throw Denied();
        try
        {
            var dot = token.IndexOf('.');
            if (dot <= 0 || dot != token.LastIndexOf('.')) throw Denied();
            var payload = Convert.FromBase64String(token[..dot]);
            var actual = Convert.FromBase64String(token[(dot + 1)..]);
            if (!CryptographicOperations.FixedTimeEquals(actual, HMACSHA256.HashData(_key, payload))) throw Denied();

            using var json = JsonDocument.Parse(payload, new() { MaxDepth = 5 });
            var value = json.RootElement;
            if (value.GetProperty("format").GetInt32() != 1) throw Denied();
            var policy = new AiActionPolicy(value.GetProperty("policy").GetString()!,
                (ToolWriteMode)value.GetProperty("mode").GetInt32(), value.GetProperty("two").GetBoolean(),
                value.GetProperty("independent").GetBoolean());
            return new(ConsentId(payload), value.GetProperty("action").GetString()!, policy, value.GetProperty("issued").GetInt64(),
                value.GetProperty("expires").GetInt64(), value.GetProperty("approvers").EnumerateArray().Select(v => v.GetString()!).ToArray());
        }
        catch (Exception error) when (error is FormatException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw Denied();
        }
    }

    private static UnauthorizedAccessException Denied() => new("The current consent or policy does not allow this action.");

    private static string ConsentId(ReadOnlySpan<byte> payload) => Convert.ToHexStringLower(SHA256.HashData(payload));

    private sealed record Consent(string Id, string Action, AiActionPolicy Policy, long Issued, long Expires, string[] Approvers);

    private sealed class DisclosureDeniedException()
        : UnauthorizedAccessException("An operator decision for the current version of the content review is required before sending.");
}
