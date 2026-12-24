using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;

namespace Ziarno.Assistant;

/// <summary>State of a pending form prefill in <see cref="AssistantFormPrefillStore"/>.</summary>
[Experimental(ZiarnoDiagnostics.AssistantContext)]
public enum AssistantFormPrefillState
{
    /// <summary>No pending prefill (or it expired or was cleared).</summary>
    None,

    /// <summary>The prefill was prepared before navigation and waits for confirmation of arrival at the target route (<see cref="AssistantFormPrefillStore.MarkArrived"/>).</summary>
    PendingNavigation,

    /// <summary>The user has arrived at the target route; the prefill is ready to be consumed once by the form.</summary>
    Arrived,
}

/// <summary>Result of an attempt to consume a form prefill once (<see cref="AssistantFormPrefillStore.TryConsume"/>).</summary>
[Experimental(ZiarnoDiagnostics.AssistantContext)]
public enum AssistantFormPrefillOutcome
{
    /// <summary>The prefill was returned and atomically removed from the store (single use).</summary>
    Consumed,

    /// <summary>No pending prefill.</summary>
    Empty,

    /// <summary>The non-empty session owner changed or is missing (tenant, user, role or session revision); the store was cleared, fail-closed.</summary>
    OwnerMismatch,

    /// <summary>The entry's time to live has elapsed (TTL measured with a monotonic clock); the store was cleared.</summary>
    Expired,

    /// <summary>The entry is still waiting for navigation to finish (<see cref="AssistantFormPrefillStore.MarkArrived"/> has not been called).</summary>
    NotArrived,

    /// <summary>The current route does not match the target route of the entry.</summary>
    RouteMismatch,

    /// <summary>The form contains unsaved user changes, so overwriting is refused.</summary>
    FormDirty,
}

/// <summary>Single-use set of fields for prefilling an editable form after navigation to the target route.</summary>
[Experimental(ZiarnoDiagnostics.AssistantContext)]
public sealed record AssistantFormPrefill(
    string TargetRoute,
    string? Place,
    string? Section,
    string? ResourceId,
    string? Label,
    IReadOnlyDictionary<string, string> Fields,
    IReadOnlyList<string> Warnings,
    DateTimeOffset StagedAt);

/// <summary>Result of a call to <see cref="AssistantFormPrefillStore.TryConsume"/>.</summary>
[Experimental(ZiarnoDiagnostics.AssistantContext)]
public readonly record struct AssistantFormPrefillConsumeResult(
    AssistantFormPrefillOutcome Outcome,
    AssistantFormPrefill? Prefill)
{
    /// <summary><see langword="true"/> when the prefill was successfully consumed and removed from the store.</summary>
    public bool IsConsumed => Outcome == AssistantFormPrefillOutcome.Consumed && Prefill is not null;
}

/// <summary>
/// Short-lived, two-phase store for form prefills, isolated by session owner.
/// <para>
/// The two-phase cycle (<c>Stage</c> → <c>MarkArrived</c> → <c>TryConsume</c>) lets navigation guards for unsaved changes
/// (for example Blazor <c>NavigationLock</c>) run before the fields are applied: if the user chooses to stay,
/// calling <see cref="CancelPending()"/> (or navigating to another route later) clears the pending entry, and on the target
/// screen <see cref="TryConsume"/> refuses to overwrite a dirty form (<c>isFormDirty: true</c>) and guarantees strict
/// single use. Any change of the non-empty <see cref="AssistantScreenOwner"/> or expiry of the monotonic TTL
/// clears the state automatically (fail-closed).
/// </para>
/// </summary>
[Experimental(ZiarnoDiagnostics.AssistantContext)]
public sealed class AssistantFormPrefillStore
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan MaxTtl = TimeSpan.FromMinutes(15);

    private static readonly IReadOnlyList<string> EmptyWarnings = Array.Empty<string>();

    private readonly TimeSpan _ttl;
    private readonly TimeProvider _timeProvider;
    private readonly int _maxFields;
    private readonly int _maxFieldValueChars;
    private readonly Lock _lock = new();

    private AssistantScreenOwner? _owner;
    private StagedEntry? _entry;

    public AssistantFormPrefillStore(
        TimeSpan? ttl = null,
        TimeProvider? timeProvider = null,
        int maxFields = 64,
        int maxFieldValueChars = 4_000)
    {
        var effectiveTtl = ttl ?? DefaultTtl;
        if (effectiveTtl <= TimeSpan.Zero || effectiveTtl > MaxTtl)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), $"TTL must be in the range (0, {MaxTtl.TotalMinutes:0} min].");
        }

        if (maxFields is < 1 or > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFields), "maxFields must be in the range 1-64.");
        }

        if (maxFieldValueChars is < 1 or > 16_000)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFieldValueChars), "maxFieldValueChars must be in the range 1-16,000.");
        }

        _ttl = effectiveTtl;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxFields = maxFields;
        _maxFieldValueChars = maxFieldValueChars;
    }

    /// <summary>
    /// Event raised outside the lock when the store state changes (staging, arrival, consumption or clearing).
    /// Exceptions of individual listeners are isolated so that they do not lose a consumed prefill or interrupt navigation.
    /// </summary>
    public event Action? Changed;

    /// <summary>Configured time to live of an entry (measured with a monotonic clock).</summary>
    public TimeSpan Ttl => _ttl;

    /// <summary>
    /// Synchronizes the active session owner. If the owner is <see langword="null"/>, empty
    /// (<see cref="AssistantScreenOwner.IsEmpty"/>) or different from the previous one (<see cref="AssistantScreenOwner.Tenant"/>,
    /// <see cref="AssistantScreenOwner.User"/>, <see cref="AssistantScreenOwner.Role"/> or
    /// <see cref="AssistantScreenOwner.SessionRevision"/>), the pending entry is cleared immediately (fail-closed).
    /// </summary>
    public void SyncOwner(AssistantScreenOwner? owner)
    {
        var effective = NormalizeOwnerOrNull(owner);
        var changed = false;
        lock (_lock)
        {
            if (effective is null || _owner != effective)
            {
                changed = _entry is not null;
                _entry = null;
                _owner = effective;
            }
        }

        if (changed)
        {
            NotifyChanged();
        }
    }

    /// <summary>
    /// Stages a single-use form prefill from an approved <see cref="AssistantAppAction"/>.
    /// Requires a non-empty <paramref name="owner"/>, a non-empty safe path in <see cref="AssistantAppAction.Route"/> and
    /// at least one field in <see cref="AssistantAppAction.PrefillFields"/>.
    /// </summary>
    public void Stage(AssistantScreenOwner owner, AssistantAppAction action, bool arrivedImmediately = false)
    {
        ValidateOwner(owner);
        ArgumentNullException.ThrowIfNull(action);
        if (string.IsNullOrWhiteSpace(action.Route))
        {
            throw new ArgumentException("The action has no target path (Route) to bind to the form.", nameof(action));
        }

        if (action.PrefillFields.Count == 0)
        {
            throw new ArgumentException("The action contains no fields to prefill (PrefillFields).", nameof(action));
        }

        Stage(
            owner,
            action.Route,
            action.PrefillFields,
            action.Place,
            action.Section,
            action.ResourceId,
            action.Label,
            action.Warnings,
            arrivedImmediately);
    }

    /// <summary>
    /// Stages a single-use form prefill for a non-empty <paramref name="owner"/> and the target path
    /// <paramref name="targetRoute"/>. A previous pending entry is replaced atomically.
    /// </summary>
    public void Stage(
        AssistantScreenOwner owner,
        string targetRoute,
        IReadOnlyDictionary<string, string> fields,
        string? place = null,
        string? section = null,
        string? resourceId = null,
        string? label = null,
        IReadOnlyList<string>? warnings = null,
        bool arrivedImmediately = false)
    {
        ValidateOwner(owner);
        ArgumentNullException.ThrowIfNull(fields);

        if (!AssistantAppActionPolicy.TryNormalizeSafeRelativeRoute(targetRoute, out var normalizedRoute))
        {
            throw new ArgumentException("TargetRoute must be a safe relative path that starts with a single '/'.", nameof(targetRoute));
        }

        if (fields.Count == 0)
        {
            throw new ArgumentException("The dictionary of prefill fields must not be empty.", nameof(fields));
        }

        if (fields.Count > _maxFields)
        {
            throw new ArgumentException($"The number of fields exceeds the limit of {_maxFields}.", nameof(fields));
        }

        var copy = new Dictionary<string, string>(fields.Count, StringComparer.Ordinal);
        foreach (var (rawKey, rawValue) in fields)
        {
            var key = AssistantScreenRules.Validate(rawKey, nameof(fields), AssistantAppActionPolicy.MaxPrefillKeyChars);
            if (rawValue is null || AssistantScreenRules.ContainsDisallowedChars(rawValue, allowLayout: true))
            {
                throw new ArgumentException($"The value of field '{key}' is null or contains disallowed characters.", nameof(fields));
            }

            var value = rawValue.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            if (value.Length > _maxFieldValueChars)
            {
                throw new ArgumentException($"The value of field '{key}' exceeds the limit of {_maxFieldValueChars} characters.", nameof(fields));
            }

            if (!copy.TryAdd(key, value))
            {
                throw new ArgumentException($"Duplicate field key '{key}' after normalization.", nameof(fields));
            }
        }

        var cleanPlace = ValidateOptional(place, nameof(place), AssistantScreenRules.DefaultMaxAreaChars);
        var cleanSection = ValidateOptional(section, nameof(section), AssistantScreenRules.DefaultMaxSectionChars);
        var cleanResourceId = ValidateOptional(resourceId, nameof(resourceId), AssistantAppActionPolicy.MaxResourceIdLimit);
        var cleanLabel = ValidateOptional(label, nameof(label), AssistantScreenRules.DefaultMaxTitleChars);

        IReadOnlyList<string> cleanWarnings = EmptyWarnings;
        if (warnings is { Count: > 0 })
        {
            var warningList = new List<string>(Math.Min(warnings.Count, AssistantAppActionPolicy.MaxWarningsPerAction));
            foreach (var warning in warnings)
            {
                if (warningList.Count >= AssistantAppActionPolicy.MaxWarningsPerAction)
                {
                    break;
                }

                var cleanWarning = AssistantScreenRules.SanitizeOrNull(warning, AssistantAppActionPolicy.MaxWarningChars, allowLayout: false);
                if (cleanWarning is not null)
                {
                    warningList.Add(cleanWarning);
                }
            }

            if (warningList.Count > 0)
            {
                cleanWarnings = Array.AsReadOnly(warningList.ToArray());
            }
        }

        var readOnlyFields = new ReadOnlyDictionary<string, string>(copy);
        var state = arrivedImmediately ? AssistantFormPrefillState.Arrived : AssistantFormPrefillState.PendingNavigation;

        lock (_lock)
        {
            var stagedAt = _timeProvider.GetUtcNow();
            var stagedTicks = _timeProvider.GetTimestamp();
            var prefill = new AssistantFormPrefill(
                normalizedRoute,
                cleanPlace,
                cleanSection,
                cleanResourceId,
                cleanLabel,
                readOnlyFields,
                cleanWarnings,
                stagedAt);

            _owner = owner;
            _entry = new StagedEntry(prefill, stagedTicks, state);
        }

        NotifyChanged();
    }

    /// <summary>
    /// Phase 2 (after the actual navigation, for example from <c>NavigationManager.LocationChanged</c>): if <paramref name="currentRoute"/>
    /// (a path without query parameters) matches <see cref="AssistantFormPrefill.TargetRoute"/> of the same non-empty
    /// owner within the TTL, switches the entry to <see cref="AssistantFormPrefillState.Arrived"/> and returns <see langword="true"/>.
    /// Navigation to another route, an invalid route, a missing or changed owner, or an expired TTL clears the entry (fail-closed) and
    /// returns <see langword="false"/>.
    /// </summary>
    public bool MarkArrived(AssistantScreenOwner? owner, string? currentRoute)
    {
        var effective = NormalizeOwnerOrNull(owner);
        var changed = false;
        var arrived = false;
        lock (_lock)
        {
            if (effective is null || _owner != effective)
            {
                changed = _entry is not null;
                _entry = null;
                _owner = effective;
            }
            else if (_entry is not null)
            {
                if (IsExpiredLocked(_entry))
                {
                    _entry = null;
                    changed = true;
                }
                else if (TryExtractSafeRoutePath(currentRoute, out var normalizedCurrent)
                    && SameRoute(normalizedCurrent, _entry.Prefill.TargetRoute))
                {
                    if (_entry.State != AssistantFormPrefillState.Arrived)
                    {
                        _entry = _entry with { State = AssistantFormPrefillState.Arrived };
                        changed = true;
                    }

                    arrived = true;
                }
                else
                {
                    // The user navigated to another route or left the target page: clear the outdated entry (fail-closed).
                    _entry = null;
                    changed = true;
                }
            }
        }

        if (changed)
        {
            NotifyChanged();
        }

        return arrived;
    }

    /// <summary>
    /// Unconditionally cancels an entry waiting in the <see cref="AssistantFormPrefillState.PendingNavigation"/> phase (for example when
    /// the user chooses to stay in the unsaved changes dialog); an entry already in the <see cref="AssistantFormPrefillState.Arrived"/>
    /// state is left untouched.
    /// </summary>
    public bool CancelPending()
    {
        var cleared = false;
        lock (_lock)
        {
            if (_entry is { State: AssistantFormPrefillState.PendingNavigation })
            {
                _entry = null;
                cleared = true;
            }
        }

        if (cleared)
        {
            NotifyChanged();
        }

        return cleared;
    }

    /// <summary>
    /// Cancels a pending prefill in the <see cref="AssistantFormPrefillState.PendingNavigation"/> phase for the given
    /// <paramref name="owner"/>. If <paramref name="owner"/> is <see langword="null"/>, empty or different from the saved
    /// owner, clears the store fail-closed (also in the <see cref="AssistantFormPrefillState.Arrived"/> state), consistently with
    /// <see cref="SyncOwner"/>, <see cref="MarkArrived"/> and <see cref="TryConsume"/>.
    /// </summary>
    public bool CancelPending(AssistantScreenOwner? owner)
    {
        var effective = NormalizeOwnerOrNull(owner);
        var cleared = false;
        lock (_lock)
        {
            if (effective is null || _owner != effective)
            {
                cleared = _entry is not null;
                _entry = null;
                _owner = effective;
            }
            else if (_entry is { State: AssistantFormPrefillState.PendingNavigation })
            {
                _entry = null;
                cleared = true;
            }
        }

        if (cleared)
        {
            NotifyChanged();
        }

        return cleared;
    }

    /// <summary>
    /// Phase 3: tries to consume the prefill once for the form at <paramref name="currentRoute"/>.
    /// Protects against leaks between owners (including an empty owner), an expired TTL, consumption before
    /// navigation has finished (<paramref name="requireArrival"/> = <see langword="true"/>) and overwriting unsaved
    /// user changes (<paramref name="isFormDirty"/> = <see langword="true"/>).
    /// </summary>
    public AssistantFormPrefillConsumeResult TryConsume(
        AssistantScreenOwner? owner,
        string? currentRoute,
        bool isFormDirty = false,
        bool requireArrival = true,
        bool clearOnDirtyForm = true)
    {
        var effective = NormalizeOwnerOrNull(owner);
        var changed = false;
        AssistantFormPrefillConsumeResult result;

        lock (_lock)
        {
            if (_entry is null)
            {
                if (effective is null || _owner != effective)
                {
                    _owner = effective;
                }

                return new AssistantFormPrefillConsumeResult(AssistantFormPrefillOutcome.Empty, null);
            }

            if (effective is null || _owner != effective)
            {
                _entry = null;
                _owner = effective;
                changed = true;
                result = new AssistantFormPrefillConsumeResult(AssistantFormPrefillOutcome.OwnerMismatch, null);
            }
            else if (IsExpiredLocked(_entry))
            {
                _entry = null;
                changed = true;
                result = new AssistantFormPrefillConsumeResult(AssistantFormPrefillOutcome.Expired, null);
            }
            else if (!TryExtractSafeRoutePath(currentRoute, out var normalizedCurrent)
                || !SameRoute(normalizedCurrent, _entry.Prefill.TargetRoute))
            {
                result = new AssistantFormPrefillConsumeResult(AssistantFormPrefillOutcome.RouteMismatch, null);
            }
            else if (requireArrival && _entry.State != AssistantFormPrefillState.Arrived)
            {
                result = new AssistantFormPrefillConsumeResult(AssistantFormPrefillOutcome.NotArrived, null);
            }
            else if (isFormDirty)
            {
                if (clearOnDirtyForm)
                {
                    _entry = null;
                    changed = true;
                }

                result = new AssistantFormPrefillConsumeResult(AssistantFormPrefillOutcome.FormDirty, null);
            }
            else
            {
                var prefill = _entry.Prefill;
                _entry = null; // strictly single use
                changed = true;
                result = new AssistantFormPrefillConsumeResult(AssistantFormPrefillOutcome.Consumed, prefill);
            }
        }

        if (changed)
        {
            NotifyChanged();
        }

        return result;
    }

    /// <summary>Returns the current store state for the given non-empty owner (checks the owner and the monotonic TTL).</summary>
    public AssistantFormPrefillState GetState(AssistantScreenOwner? owner)
    {
        var effective = NormalizeOwnerOrNull(owner);
        var expired = false;
        AssistantFormPrefillState state;
        lock (_lock)
        {
            if (_entry is null || effective is null || _owner != effective)
            {
                return AssistantFormPrefillState.None;
            }

            if (IsExpiredLocked(_entry))
            {
                _entry = null;
                expired = true;
                state = AssistantFormPrefillState.None;
            }
            else
            {
                state = _entry.State;
            }
        }

        if (expired)
        {
            NotifyChanged();
        }

        return state;
    }

    /// <summary>Whether an unexpired entry (pending or ready) exists for the given non-empty owner and route.</summary>
    public bool HasPendingFor(AssistantScreenOwner? owner, string? targetRoute)
    {
        var effective = NormalizeOwnerOrNull(owner);
        if (effective is null || !TryExtractSafeRoutePath(targetRoute, out var normalizedRoute))
        {
            return false;
        }

        var expired = false;
        bool matches;
        lock (_lock)
        {
            if (_entry is null || _owner != effective)
            {
                return false;
            }

            if (IsExpiredLocked(_entry))
            {
                _entry = null;
                expired = true;
                matches = false;
            }
            else
            {
                matches = SameRoute(_entry.Prefill.TargetRoute, normalizedRoute);
            }
        }

        if (expired)
        {
            NotifyChanged();
        }

        return matches;
    }

    /// <summary>Removes the pending entry from the store immediately.</summary>
    public void Clear()
    {
        var cleared = false;
        lock (_lock)
        {
            if (_entry is not null)
            {
                _entry = null;
                cleared = true;
            }
        }

        if (cleared)
        {
            NotifyChanged();
        }
    }

    /// <summary>
    /// The same route written directly ("/zgłoszenia/nowe" in a rule) and encoded (as the address of the page has it). Both have passed the check of the
    /// segments, which refuses an encoded "/", "%", "?" and "#", so decoding cannot make two different routes equal.
    /// </summary>
    private static bool SameRoute(string first, string second) =>
        string.Equals(first, second, StringComparison.Ordinal)
        || string.Equals(Uri.UnescapeDataString(first), Uri.UnescapeDataString(second), StringComparison.Ordinal);

    internal static bool TryExtractSafeRoutePath(string? routeWithOptionalQuery, [NotNullWhen(true)] out string? normalizedPath)
    {
        normalizedPath = null;
        if (string.IsNullOrEmpty(routeWithOptionalQuery)
            || AssistantScreenRules.ContainsDisallowedChars(routeWithOptionalQuery, allowLayout: false)
            || routeWithOptionalQuery.Contains('#', StringComparison.Ordinal))
        {
            return false;
        }

        var qIdx = routeWithOptionalQuery.IndexOf('?');
        var pathPart = qIdx >= 0 ? routeWithOptionalQuery[..qIdx] : routeWithOptionalQuery;
        return AssistantAppActionPolicy.TryNormalizeSafeRelativeRoute(pathPart, out normalizedPath);
    }

    private static AssistantScreenOwner? NormalizeOwnerOrNull(AssistantScreenOwner? owner) =>
        owner is null || owner.IsEmpty ? null : owner;

    private static void ValidateOwner(AssistantScreenOwner owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (owner.IsEmpty)
        {
            throw new ArgumentException("AssistantScreenOwner must not be empty (at least one session identifier is required).", nameof(owner));
        }
    }

    private bool IsExpiredLocked(StagedEntry entry)
    {
        var elapsed = _timeProvider.GetElapsedTime(entry.StagedTicks);
        return elapsed < TimeSpan.Zero || elapsed >= _ttl;
    }

    private static string? ValidateOptional(string? value, string paramName, int maxChars)
    {
        if (value is null)
        {
            return null;
        }

        if (AssistantScreenRules.ContainsDisallowedChars(value, allowLayout: false))
        {
            throw new ArgumentException($"Field {paramName} contains disallowed characters.", paramName);
        }

        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        if (trimmed.Length > maxChars)
        {
            throw new ArgumentException($"Field {paramName} exceeds the limit of {maxChars} characters.", paramName);
        }

        return trimmed;
    }

    private void NotifyChanged()
    {
        var handlers = Changed;
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action)handler)();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Errors of individual UI listeners (for example an unmounted component) are isolated so that the consumed data is not lost.
            }
        }
    }

    private sealed record StagedEntry(
        AssistantFormPrefill Prefill,
        long StagedTicks,
        AssistantFormPrefillState State);
}
