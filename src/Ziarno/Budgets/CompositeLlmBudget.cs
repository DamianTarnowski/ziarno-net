using System.Buffers;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Ziarno.Tools;

namespace Ziarno.Budgets;

/// <summary>Enforcement mode of a single tier in <see cref="CompositeLlmBudget"/>.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
public enum BudgetTierMode
{
    /// <summary>Exceeding this tier's limit rejects the request before HTTP and rolls back the reservations of earlier tiers.</summary>
    Block = 1,

    /// <summary>The tier records the cost while it fits in the limit, but only reports an exceeded limit to the observer, without blocking the call.</summary>
    Monitor = 2,
}

/// <summary>Event raised when the limit is exceeded in a tier running in <see cref="BudgetTierMode.Monitor"/> mode.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed record BudgetTierMonitorEvent(
    string TierName,
    BudgetRequest OriginalRequest,
    BudgetRequest MappedRequest,
    LlmException Exception);

/// <summary>
/// A single budget tier in <see cref="CompositeLlmBudget"/> (for example a shared tenant/user budget, a case budget or
/// an organization budget).
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed class BudgetTier
{
    public const int MaxNameChars = 64;
    public const int MaxScopeChars = 128;

    public BudgetTier(
        string name,
        ILlmBudget budget,
        BudgetTierMode mode = BudgetTierMode.Block,
        Func<BudgetRequest, CancellationToken, ValueTask<BudgetRequest?>>? mapRequestAsync = null,
        bool requireMappedRequest = false,
        Func<BudgetTierMonitorEvent, CancellationToken, ValueTask>? onMonitorExceededAsync = null)
    {
        Name = ValidateIdentifier(name, nameof(name), MaxNameChars);
        ArgumentNullException.ThrowIfNull(budget);
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown BudgetTierMode value.");
        }

        Budget = budget;
        Mode = mode;
        MapRequestAsync = mapRequestAsync;
        RequireMappedRequest = requireMappedRequest;
        OnMonitorExceededAsync = onMonitorExceededAsync;
    }

    public string Name { get; }

    public ILlmBudget Budget { get; }

    public BudgetTierMode Mode { get; }

    /// <summary>
    /// Changes the request for this tier's budget (payer, estimate, task, model, time to live); a null result skips the tier. The currency has
    /// to stay the same, because every tier is settled with the actual cost in the currency of the model's pricing.
    /// </summary>
    public Func<BudgetRequest, CancellationToken, ValueTask<BudgetRequest?>>? MapRequestAsync { get; }

    public bool RequireMappedRequest { get; }

    public Func<BudgetTierMonitorEvent, CancellationToken, ValueTask>? OnMonitorExceededAsync { get; }

    internal Func<BudgetSubject, BudgetSubject?>? DeterministicSubjectMapper { get; init; }

    /// <summary>
    /// Creates a tier that passes the request on without changing the payer (for example the main budget of a tenant and user).
    /// Note: the <c>SubjectLimits</c> cache in <see cref="InMemoryLlmBudget"/> is keyed by the pair <c>(Tenant, User)</c> without
    /// <see cref="BudgetSubject.Scope"/>. In a <see cref="PassThrough"/> tier, do not make the <c>SubjectLimits</c> delegate depend on
    /// <see cref="BudgetSubject.Scope"/>; use <see cref="ForScope"/> for limits per scope.
    /// </summary>
    public static BudgetTier PassThrough(
        string name,
        ILlmBudget budget,
        BudgetTierMode mode = BudgetTierMode.Block,
        Func<BudgetTierMonitorEvent, CancellationToken, ValueTask>? onMonitorExceededAsync = null) =>
        new(name, budget, mode, mapRequestAsync: null, requireMappedRequest: false, onMonitorExceededAsync)
        {
            DeterministicSubjectMapper = static subject => subject,
        };

    /// <summary>
    /// Creates a tier settled by <see cref="BudgetSubject.Scope"/> (for example a case, or a group/organization within a tenant).
    /// It encodes the pair <c>(Tenant, Scope)</c> without collisions using <see cref="EncodeScopeTenant"/>, so the same scope identifier in
    /// two different tenants never gets mixed up. <see langword="null"/>, an empty string and whitespace only in
    /// <see cref="BudgetSubject.Scope"/> are treated as no scope. When <paramref name="requireScope"/> is <see langword="true"/>, a missing
    /// scope stops the call before HTTP in <see cref="BudgetTierMode.Block"/> mode and is reported to the observer in
    /// <see cref="BudgetTierMode.Monitor"/> mode. When the same <see cref="ILlmBudget"/> instance is shared between
    /// <see cref="PassThrough"/> and <see cref="ForScope"/>, tenant identifiers (<c>Tenant</c>) should not start with the prefix
    /// <c>"scope:"</c>.
    /// </summary>
    public static BudgetTier ForScope(
        string name,
        ILlmBudget scopeBudget,
        bool requireScope = false,
        BudgetTierMode mode = BudgetTierMode.Block,
        string? scopeTenantPrefix = null,
        bool includeUser = false,
        Func<BudgetTierMonitorEvent, CancellationToken, ValueTask>? onMonitorExceededAsync = null)
    {
        var prefix = scopeTenantPrefix is null ? "" : ValidateIdentifier(scopeTenantPrefix, nameof(scopeTenantPrefix), 32);
        var normalizedPrefix = prefix.Length == 0 ? null : prefix;
        BudgetSubject? MapSubject(BudgetSubject subject)
        {
            if (string.IsNullOrWhiteSpace(subject.Scope))
            {
                return null;
            }

            var encodedTenant = EncodeScopeTenant(subject.Tenant, subject.Scope, normalizedPrefix);
            return new BudgetSubject(encodedTenant, includeUser ? subject.User : null);
        }

        return new BudgetTier(
            name,
            scopeBudget,
            mode,
            mapRequestAsync: (request, _) =>
            {
                var mappedSubject = MapSubject(request.Subject);
                return ValueTask.FromResult<BudgetRequest?>(mappedSubject is null ? null : request with { Subject = mappedSubject });
            },
            requireMappedRequest: requireScope,
            onMonitorExceededAsync: onMonitorExceededAsync)
        {
            DeterministicSubjectMapper = MapSubject,
        };
    }

    /// <summary>
    /// Encodes the pair <c>(tenant, scope)</c> deterministically and without collisions (with length prefixes) into a tenant key for the
    /// inner budget of a <see cref="ForScope"/> tier. Use it to set limits per case/organization or to read spending.
    /// </summary>
    public static string EncodeScopeTenant(string tenant, string scope, string? scopeTenantPrefix = null)
    {
        var cleanTenant = ValidateIdentifier(tenant, nameof(tenant), 256);
        var cleanScope = ValidateIdentifier(scope, nameof(scope), MaxScopeChars);
        var cleanPrefix = scopeTenantPrefix is null ? "" : ValidateIdentifier(scopeTenantPrefix, nameof(scopeTenantPrefix), 32);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"scope:{cleanPrefix.Length}:{cleanPrefix}:{cleanTenant.Length}:{cleanTenant}:{cleanScope}");
    }

    /// <summary>
    /// Whether a tenant key of a budget is the tenant itself or one of its cost scopes (<see cref="EncodeScopeTenant"/>). Your own budget needs it
    /// to change the limits of a whole tenant or to remove a user from all its scopes.
    /// </summary>
    public static bool BelongsTo(string key, string tenant)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(tenant);
        if (string.Equals(key, tenant, StringComparison.Ordinal))
        {
            return true;
        }

        return key.StartsWith("scope:", StringComparison.Ordinal)
            && Part(key, 6) is { } prefix
            && Part(key, prefix.Next) is { } owner
            && string.Equals(owner.Text, tenant, StringComparison.Ordinal);

        static (string Text, int Next)? Part(string key, int start)
        {
            var colon = start < key.Length ? key.IndexOf(':', start) : -1;
            return colon > start && int.TryParse(key.AsSpan(start, colon - start), NumberStyles.None, CultureInfo.InvariantCulture, out var length)
                && length < key.Length - colon - 1 && key[colon + 1 + length] == ':'
                ? (key.Substring(colon + 1, length), colon + length + 2)
                : null;
        }
    }

    internal static string ValidateIdentifier(string value, string paramName, int maxLength)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, paramName);
        if (value.Length > maxLength)
        {
            throw new ArgumentException($"A budget identifier must have from 1 to {maxLength} characters.", paramName);
        }

        if (!string.Equals(value, value.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException("A budget identifier must not have leading or trailing whitespace.", paramName);
        }

        var span = value.AsSpan();
        while (!span.IsEmpty)
        {
            var status = Rune.DecodeFromUtf16(span, out var rune, out var consumed);
            if (status != OperationStatus.Done
                || UntrustedData.IsHiddenRune(rune)
                || rune.Value is '\r' or '\n' or '\t' or 0x2028 or 0x2029)
            {
                throw new ArgumentException("The budget identifier contains disallowed control characters, hidden characters, line breaks or unpaired surrogates.", paramName);
            }

            span = span[consumed..];
        }

        return value;
    }
}

/// <summary>
/// Multi-tier <see cref="ILlmBudget"/> composite that combines independent limit tiers (for example a tenant/user budget plus a case or
/// organization budget). It guarantees atomic rollback of earlier reservations in reverse order when a later tier refuses or fails. It
/// supports the <see cref="BudgetTierMode.Block"/> and <see cref="BudgetTierMode.Monitor"/> modes (Monitor events are emitted only after
/// all tiers have passed) and settles all reserved tiers idempotently, without double charging when a partial failure is retried. It also
/// handles durable reservations (<c>ExportDurableState</c>/<c>RestoreDurableReservation</c>/<c>SettleDurableAsync</c>), bound by a SHA-256
/// fingerprint of the payer and by the tier names, without reflection (Native AOT).
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed partial class CompositeLlmBudget : ILlmBudget
{
    public const int MaxTiers = 16;
    public const int MaxNestingDepth = 4;
    public const int MaxDurableStateChars = 64 * 1024;

    private static readonly AsyncLocal<ActiveChainNode?> ActiveChain = new();

    private static readonly AsyncLocal<bool> InMonitorObserver = new();

    private readonly BudgetTier[] _tiers;
    private readonly ReadOnlyCollection<BudgetTier> _readOnlyTiers;
    private readonly Dictionary<string, int> _tierIndexByName;
    private readonly int _nestingDepth;
    private readonly ILogger _logger;

    public CompositeLlmBudget(IReadOnlyList<BudgetTier> tiers, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(tiers);
        if (tiers.Count == 0 || tiers.Count > MaxTiers)
        {
            throw new ArgumentOutOfRangeException(nameof(tiers), tiers.Count, $"The number of budget tiers must be in the range [1, {MaxTiers}].");
        }

        var copy = new BudgetTier[tiers.Count];
        var indexByName = new Dictionary<string, int>(tiers.Count, StringComparer.Ordinal);
        var maxChildDepth = 0;

        for (var i = 0; i < tiers.Count; i++)
        {
            var tier = tiers[i] ?? throw new ArgumentException("The list of budget tiers must not contain a null element.", nameof(tiers));
            if (!indexByName.TryAdd(tier.Name, i))
            {
                throw new ArgumentException($"Duplicate budget tier name '{tier.Name}'.", nameof(tiers));
            }

            if (tier.Budget is CompositeLlmBudget nested)
            {
                maxChildDepth = Math.Max(maxChildDepth, nested._nestingDepth + 1);
                if (maxChildDepth >= MaxNestingDepth)
                {
                    throw new ArgumentException(
                        $"The maximum nesting depth of CompositeLlmBudget ({MaxNestingDepth}) was exceeded.",
                        nameof(tiers));
                }
            }

            copy[i] = tier;
        }

        _tiers = copy;
        _readOnlyTiers = Array.AsReadOnly(copy);
        _tierIndexByName = indexByName;
        _nestingDepth = maxChildDepth;
        _logger = logger ?? NullLogger.Instance;
    }

    public IReadOnlyList<BudgetTier> Tiers => _readOnlyTiers;

    public async ValueTask<BudgetReservation> ReserveAsync(BudgetRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Subject is null)
        {
            throw new ArgumentException("A reservation request must specify the payer (Subject).", nameof(request));
        }

        var chain = EnterActiveGuard();
        var reserved = new List<ReservedTierEntry>(_tiers.Length);
        List<(BudgetTier Tier, BudgetRequest Mapped, LlmException Exception)>? pendingMonitorEvents = null;

        try
        {
            for (var i = 0; i < _tiers.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var tier = _tiers[i];
                BudgetRequest? mapped;
                if (tier.MapRequestAsync is { } mapper)
                {
                    mapped = await mapper(request, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    mapped = request;
                }

                if (mapped is null)
                {
                    if (!tier.RequireMappedRequest)
                    {
                        continue;
                    }

                    var missingEx = LlmBudget.Exceeded(request, $"required scope ({tier.Name})", 0m, 0m);
                    if (tier.Mode == BudgetTierMode.Monitor)
                    {
                        (pendingMonitorEvents ??= []).Add((tier, request, missingEx));
                        continue;
                    }

                    if (request.AlreadyIncurred)
                    {
                        continue;   // nothing to stop any more; the other tiers are charged
                    }

                    throw missingEx;
                }

                if (mapped.Subject is null)
                {
                    throw new InvalidOperationException($"The mapper of budget tier '{tier.Name}' returned a request with an empty Subject.");
                }

                if (!string.Equals(mapped.Currency, request.Currency, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"The mapper of budget tier '{tier.Name}' changed the currency from {request.Currency} to {mapped.Currency}. " +
                        "The actual cost is settled in the currency of the model's pricing, so every tier has to keep it.");
                }

                if (request.AlreadyIncurred && !mapped.AlreadyIncurred)
                {
                    mapped = mapped with { AlreadyIncurred = true };   // a fact about the cost, also when the mapper builds a new request
                }

                if (request.CostUnknown && !mapped.CostUnknown)
                {
                    mapped = mapped with { CostUnknown = true };
                }

                try
                {
                    var innerReservation = await tier.Budget.ReserveAsync(mapped, cancellationToken).ConfigureAwait(false)
                        ?? throw new InvalidOperationException($"The budget of tier '{tier.Name}' returned null instead of a BudgetReservation.");
                    reserved.Add(new ReservedTierEntry(i, mapped, innerReservation));
                }
                catch (LlmException ex) when (tier.Mode == BudgetTierMode.Monitor && (ex.Kind == LlmErrorKind.BudgetExceeded
                    || ex is { Kind: LlmErrorKind.InvalidRequest, ProviderCode: LlmException.BudgetCurrencyMismatchCode }))
                {
                    (pendingMonitorEvents ??= []).Add((tier, mapped, ex));
                }
            }

            // Monitor events are sent only after all tiers have passed (a later Block refusal does not raise a false alarm).
            if (pendingMonitorEvents is { Count: > 0 })
            {
                foreach (var (tier, mapped, ex) in pendingMonitorEvents)
                {
                    await NotifyMonitorAsync(tier, request, mapped, ex, cancellationToken).ConfigureAwait(false);
                }
            }

            return new BudgetReservation(request, new CompositeReservationState(this, reserved.ToArray()));
        }
        catch
        {
            await RollbackReservedAsync(reserved).ConfigureAwait(false);
            throw;
        }
        finally
        {
            Leave(chain);
        }
    }

    public async ValueTask SettleAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        var state = ValidateOwnedState(reservation);
        if (state.Entries.Length == 0)
        {
            return;
        }

        var normalizedActual = Math.Max(0m, actualCost);
        var chain = EnterActiveGuard();
        List<Exception>? failures = null;

        try
        {
            foreach (var entry in state.Entries)
            {
                if (!entry.Reservation.TryClaimSettlement())
                {
                    continue;
                }

                try
                {
                    // Settlement of all tiers must complete even after the caller's request is canceled (consistent with BudgetGuard and the rollback).
                    await _tiers[entry.TierIndex].Budget.SettleAsync(entry.Reservation, normalizedActual, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    entry.Reservation.ReleaseSettlementClaim();
                    (failures ??= []).Add(ex);
                }
            }
        }
        finally
        {
            Leave(chain);
        }

        ThrowIfAnyFailures(failures);
    }

    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public string? ExportDurableState(BudgetReservation reservation)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        if (reservation.State is not CompositeReservationState state
            || !ReferenceEquals(state.Owner, this)
            || state.Entries.Length == 0)
        {
            // Fail closed: without at least one reserved tier there is no durable "exactly once" gate.
            return null;
        }

        if (reservation.Request?.Subject is null)
        {
            return null;
        }

        var chain = EnterActiveGuard();
        try
        {
            var wireEntries = new CompositeDurableEntry[state.Entries.Length];
            for (var i = 0; i < state.Entries.Length; i++)
            {
                var entry = state.Entries[i];
                var tier = _tiers[entry.TierIndex];
                var innerDurable = tier.Budget.ExportDurableState(entry.Reservation);
                if (innerDurable is null)
                {
                    // Fail closed: the composite's durable state is created only when every reserved tier supports it.
                    return null;
                }

                // The task marks an entry that carries the tier's own task, model and time to live (a mapped null time to live included).
                var (outer, mapped) = (reservation.Request, entry.MappedRequest);
                var ownCall = mapped.Task != outer.Task || mapped.Model != outer.Model || mapped.TimeToLive != outer.TimeToLive;
                wireEntries[i] = new CompositeDurableEntry(
                    tier.Name,
                    innerDurable,
                    mapped.Subject.Tenant,
                    mapped.Subject.User,
                    mapped.Subject.Scope,
                    mapped.EstimatedCost == outer.EstimatedCost ? null : mapped.EstimatedCost,
                    mapped.Currency == outer.Currency ? null : mapped.Currency,
                    ownCall ? mapped.Task : null,
                    ownCall ? mapped.Model : null,
                    ownCall ? mapped.TimeToLive : null);
            }

            var fingerprint = ComputeSubjectFingerprint(reservation.Request.Subject);
            return JsonSerializer.Serialize(
                new CompositeDurableWire(1, fingerprint, wireEntries),
                CompositeBudgetJsonContext.Default.CompositeDurableWire);
        }
        finally
        {
            Leave(chain);
        }
    }

    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public BudgetReservation? RestoreDurableReservation(BudgetRequest request, string durableState)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Subject is null
            || string.IsNullOrWhiteSpace(durableState)
            || durableState.Length > MaxDurableStateChars)
        {
            return null;
        }

        CompositeDurableWire? wire;
        try
        {
            wire = JsonSerializer.Deserialize(durableState, CompositeBudgetJsonContext.Default.CompositeDurableWire);
        }
        catch (JsonException)
        {
            return null;
        }

        if (wire is null
            || wire.Version != 1
            || string.IsNullOrWhiteSpace(wire.SubjectFingerprint)
            || wire.Entries is null
            || wire.Entries.Length == 0
            || wire.Entries.Length > _tiers.Length)
        {
            return null;
        }

        // Protects against substituting the durable state of another tenant, user or scope.
        var expectedFingerprint = ComputeSubjectFingerprint(request.Subject);
        if (!FixedTimeEqualsAscii(wire.SubjectFingerprint, expectedFingerprint))
        {
            return null;
        }

        var chain = EnterActiveGuard();
        try
        {
            var restored = new ReservedTierEntry[wire.Entries.Length];
            var seenTiers = new HashSet<string>(wire.Entries.Length, StringComparer.Ordinal);
            for (var i = 0; i < wire.Entries.Length; i++)
            {
                var item = wire.Entries[i];
                if (item is null
                    || string.IsNullOrWhiteSpace(item.TierName)
                    || !_tierIndexByName.TryGetValue(item.TierName, out var tierIndex)
                    || !seenTiers.Add(item.TierName)
                    || string.IsNullOrWhiteSpace(item.InnerState)
                    || string.IsNullOrWhiteSpace(item.Tenant))
                {
                    return null;
                }

                var tier = _tiers[tierIndex];
                var restoredSubject = new BudgetSubject(item.Tenant, item.User) { Scope = item.Scope };
                if (tier.DeterministicSubjectMapper is { } detMap)
                {
                    BudgetSubject? expectedSubject;
                    try
                    {
                        expectedSubject = detMap(request.Subject);
                    }
                    catch (ArgumentException)
                    {
                        return null;
                    }

                    if (expectedSubject is null
                        || !string.Equals(restoredSubject.Tenant, expectedSubject.Tenant, StringComparison.Ordinal)
                        || !string.Equals(restoredSubject.User, expectedSubject.User, StringComparison.Ordinal)
                        || !string.Equals(restoredSubject.Scope, expectedSubject.Scope, StringComparison.Ordinal))
                    {
                        return null;
                    }
                }

                // The tier gets the request it reserved: the settlement has to subtract the same amount, and a budget may compare the other fields.
                var mappedReq = request with
                {
                    Subject = restoredSubject,
                    EstimatedCost = item.EstimatedCost ?? request.EstimatedCost,
                    Currency = item.Currency ?? request.Currency,
                    Task = item.Task ?? request.Task,
                    Model = item.Model ?? request.Model,
                    TimeToLive = item.Task is null ? request.TimeToLive : item.TimeToLive,
                };
                var innerReservation = tier.Budget.RestoreDurableReservation(mappedReq, item.InnerState);
                if (innerReservation is null)
                {
                    return null;
                }

                restored[i] = new ReservedTierEntry(tierIndex, mappedReq, innerReservation);
            }

            return new BudgetReservation(request, new CompositeReservationState(this, restored));
        }
        finally
        {
            Leave(chain);
        }
    }

    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public async ValueTask<BudgetSettlement> SettleDurableAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        var state = ValidateOwnedState(reservation);
        if (state.Entries.Length == 0)
        {
            return Interlocked.Exchange(ref state.DurableCompleted, 1) != 0
                ? BudgetSettlement.AlreadySettled
                : BudgetSettlement.Settled;
        }

        var normalizedActual = Math.Max(0m, actualCost);
        var chain = EnterActiveGuard();
        List<Exception>? failures = null;

        try
        {
            // The last tier decides who won: every restoration has the tiers in the same order, and the last one is settled only after all the
            // others, so exactly one collector gets an outcome other than AlreadySettled from it. A failure earlier leaves it for the repetition.
            for (var i = 0; i < state.Entries.Length; i++)
            {
                if (i == state.Entries.Length - 1 && failures is not null)
                {
                    break;
                }

                var existing = Volatile.Read(ref state.EntryDurableStatus[i]);
                if (existing != 0)
                {
                    continue;
                }

                var entry = state.Entries[i];
                if (!entry.Reservation.TryClaimSettlement())
                {
                    // Another thread is settling the same reservation object; it also settles the remaining tiers.
                    ThrowIfAnyFailures(failures);
                    return BudgetSettlement.AlreadySettled;
                }

                try
                {
                    var outcome = await _tiers[entry.TierIndex].Budget
                        .SettleDurableAsync(entry.Reservation, normalizedActual, CancellationToken.None)
                        .ConfigureAwait(false);
                    var encoded = outcome switch
                    {
                        BudgetSettlement.Settled => 1,
                        BudgetSettlement.SettledWithoutReservation => 2,
                        BudgetSettlement.AlreadySettled => 3,
                        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown BudgetSettlement value returned by a budget tier."),
                    };
                    Volatile.Write(ref state.EntryDurableStatus[i], encoded);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    entry.Reservation.ReleaseSettlementClaim();
                    (failures ??= []).Add(ex);
                }
            }
        }
        finally
        {
            Leave(chain);
        }

        ThrowIfAnyFailures(failures);

        if (Interlocked.Exchange(ref state.DurableCompleted, 1) != 0)
        {
            return BudgetSettlement.AlreadySettled;
        }

        if (state.EntryDurableStatus[^1] == 3)
        {
            return BudgetSettlement.AlreadySettled;
        }

        return state.EntryDurableStatus.Contains(1) ? BudgetSettlement.Settled : BudgetSettlement.SettledWithoutReservation;
    }

    private CompositeReservationState ValidateOwnedState(BudgetReservation reservation)
    {
        if (reservation.State is not CompositeReservationState state)
        {
            throw new InvalidOperationException("The reservation does not come from CompositeLlmBudget.");
        }

        if (!ReferenceEquals(state.Owner, this))
        {
            throw new InvalidOperationException("The reservation belongs to another CompositeLlmBudget instance.");
        }

        return state;
    }

    private ActiveChainNode EnterActiveGuard()
    {
        var previous = ActiveChain.Value;
        var depth = 0;
        for (var node = previous; node is not null; node = node.Parent)
        {
            // Work started in the background by an observer inherits the chain, but the operation it comes from may have ended.
            if (!node.Active)
            {
                continue;
            }

            if (ReferenceEquals(node.Budget, this))
            {
                throw new InvalidOperationException("Cyclic nesting of CompositeLlmBudget detected.");
            }

            depth++;
            if (depth >= MaxNestingDepth)
            {
                throw new InvalidOperationException($"The maximum nesting depth of CompositeLlmBudget ({MaxNestingDepth}) was exceeded.");
            }
        }

        var entered = new ActiveChainNode(this, previous);
        ActiveChain.Value = entered;
        return entered;
    }

    private static void Leave(ActiveChainNode node)
    {
        node.Active = false;
        ActiveChain.Value = node.Parent;
    }

    /// <summary>A budget observer runs outside the budget operation, so a model call it makes is not a cycle. Only in an async method, which restores the flow.</summary>
    internal static void LeaveForObserver() => ActiveChain.Value = null;

    private static string ComputeSubjectFingerprint(BudgetSubject subject)
    {
        var tenant = subject.Tenant ?? "";
        var userPart = subject.User is null
            ? "N"
            : string.Create(CultureInfo.InvariantCulture, $"S{subject.User.Length}:{subject.User}");
        var scopePart = subject.Scope is null
            ? "N"
            : string.Create(CultureInfo.InvariantCulture, $"S{subject.Scope.Length}:{subject.Scope}");
        var canonical = string.Create(
            CultureInfo.InvariantCulture,
            $"v1:{tenant.Length}:{tenant}:{userPart}:{scopePart}");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(hash);
    }

    private static bool FixedTimeEqualsAscii(string a, string b)
    {
        var bytesA = Encoding.UTF8.GetBytes(a);
        var bytesB = Encoding.UTF8.GetBytes(b);
        return bytesA.Length == bytesB.Length && CryptographicOperations.FixedTimeEquals(bytesA, bytesB);
    }

    private async ValueTask RollbackReservedAsync(List<ReservedTierEntry> reserved)
    {
        for (var i = reserved.Count - 1; i >= 0; i--)
        {
            var entry = reserved[i];
            if (!entry.Reservation.TryClaimSettlement())
            {
                continue;
            }

            try
            {
                await _tiers[entry.TierIndex].Budget.SettleAsync(entry.Reservation, 0m, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogRollbackFailed(_logger, _tiers[entry.TierIndex].Name, entry.MappedRequest.Subject.Tenant, LoggedException.From(ex));
            }
        }
    }

    private async ValueTask NotifyMonitorAsync(
        BudgetTier tier,
        BudgetRequest original,
        BudgetRequest mapped,
        LlmException exception,
        CancellationToken cancellationToken)
    {
        // A model call made by the observer is over the same limit; reporting it again would never end.
        if (tier.OnMonitorExceededAsync is not { } handler || InMonitorObserver.Value)
        {
            return;
        }

        InMonitorObserver.Value = true;
        LeaveForObserver();
        try
        {
            await handler(new BudgetTierMonitorEvent(tier.Name, original, mapped, exception), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogMonitorCallbackFailed(_logger, tier.Name, mapped.Subject.Tenant, LoggedException.From(ex));
        }
    }

    private static void ThrowIfAnyFailures(List<Exception>? failures)
    {
        if (failures is null || failures.Count == 0)
        {
            return;
        }

        if (failures.Count == 1)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }

        throw new AggregateException("At least two budget tiers reported an error while settling the reservation.", failures);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not roll back the reservation of budget tier {Tier} ({Tenant}) after a later tier rejected the request")]
    private static partial void LogRollbackFailed(ILogger logger, string tier, string tenant, LoggedException exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The Monitor mode observer of budget tier {Tier} ({Tenant}) threw an exception")]
    private static partial void LogMonitorCallbackFailed(ILogger logger, string tier, string tenant, LoggedException exception);

    private sealed class ActiveChainNode(CompositeLlmBudget budget, ActiveChainNode? parent)
    {
        public CompositeLlmBudget Budget { get; } = budget;

        public ActiveChainNode? Parent { get; } = parent;

        public volatile bool Active = true;
    }

    private readonly record struct ReservedTierEntry(int TierIndex, BudgetRequest MappedRequest, BudgetReservation Reservation);

    private sealed class CompositeReservationState(CompositeLlmBudget owner, ReservedTierEntry[] entries)
    {
        public CompositeLlmBudget Owner { get; } = owner;
        public ReservedTierEntry[] Entries { get; } = entries;
        public int[] EntryDurableStatus { get; } = new int[entries.Length];
        public int DurableCompleted;
    }
}

internal sealed record CompositeDurableWire(int Version, string SubjectFingerprint, CompositeDurableEntry[] Entries);

internal sealed record CompositeDurableEntry(
    string TierName,
    string InnerState,
    string Tenant,
    string? User = null,
    string? Scope = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? EstimatedCost = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Currency = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Task = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TimeSpan? TimeToLive = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    MaxDepth = 16)]
[JsonSerializable(typeof(CompositeDurableWire))]
internal sealed partial class CompositeBudgetJsonContext : JsonSerializerContext;
