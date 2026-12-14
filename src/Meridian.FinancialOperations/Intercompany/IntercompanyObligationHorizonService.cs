using Meridian.Contracts.Ledger;

namespace Meridian.FinancialOperations.Intercompany;

/// <summary>
/// Maker-checker lifecycle of the per-tenant obligation expiry horizon (ADR-036). A proposal changes nothing until someone
/// other than its proposer approves it; approval supersedes the previously active setting. Without an active setting the
/// monitor keeps its 30-day default, and a request that names a horizon always wins.
/// </summary>
public sealed class IntercompanyObligationHorizonService(IIntercompanyObligationHorizonStore store, TimeProvider? clock = null)
{
    public const int MaximumReasonLength = 500;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<IntercompanyObligationHorizonDto> GetAsync(string tenantId, CancellationToken ct = default)
    {
        var settings = await store.ListAsync(Tenant(tenantId), ct).ConfigureAwait(false);
        var active = Effective(settings);
        return new(active?.ExpiryHorizonDays ?? IntercompanyObligationHorizonDefaults.Days, active?.SettingId, active?.Version,
            settings.OrderByDescending(item => item.Events[0].RecordedAt).ThenBy(item => item.SettingId).ToArray());
    }

    /// <summary>The horizon a read uses: the caller's explicit value, else the tenant's active setting, else 30 days.</summary>
    public async Task<int> ResolveAsync(string tenantId, int? requested, CancellationToken ct = default)
        => requested ?? (await GetAsync(tenantId, ct).ConfigureAwait(false)).ExpiryHorizonDays;

    public async Task<IntercompanyObligationHorizonSettingDto> ProposeAsync(string tenantId, string? companyId, string actor,
        ProposeIntercompanyObligationHorizonRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var tenant = Tenant(tenantId);
        if (request.RequestId == Guid.Empty)
            throw new ArgumentException("A proposal request identity is required.");
        if (request.ExpiryHorizonDays is < 0 or > IntercompanyObligationHorizonDefaults.MaximumDays)
            throw new ArgumentException($"The expiry horizon must be between 0 and {IntercompanyObligationHorizonDefaults.MaximumDays} calendar days.");
        var settings = await store.ListAsync(tenant, ct).ConfigureAwait(false);
        if (settings.FirstOrDefault(item => item.Events.Any(step => step.RequestId == request.RequestId)) is { } replay)
        {
            // A retried proposal returns the setting it created; the identity reused for another step conflicts.
            _ = IsReplay(replay, request.RequestId, IntercompanyObligationHorizonActionDto.Propose);
            return replay;
        }
        if (settings.Any(item => item.Status == IntercompanyObligationHorizonStatusDto.Proposed))
            throw new InvalidOperationException("A horizon change is already awaiting review; approve or reject it first.");
        var next = new IntercompanyObligationHorizonSettingDto(Guid.NewGuid(), tenant, companyId, request.ExpiryHorizonDays, 1,
            IntercompanyObligationHorizonStatusDto.Proposed, null,
            [new(Guid.NewGuid(), request.RequestId, IntercompanyObligationHorizonActionDto.Propose, Actor(actor), _clock.GetUtcNow(),
                Text(request.Reason, "A reason"))]);
        return await store.AppendAsync(next, 0, ct).ConfigureAwait(false);
    }

    public async Task<IntercompanyObligationHorizonSettingDto> DecideAsync(string tenantId, string actor, Guid settingId,
        DecideIntercompanyObligationHorizonRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var tenant = Tenant(tenantId);
        var reviewer = Actor(actor);
        if (request.RequestId == Guid.Empty)
            throw new ArgumentException("A decision request identity is required.");
        var current = await store.GetAsync(tenant, settingId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("The horizon setting was not found in this tenant.");
        if (IsReplay(current, request.RequestId, request.Action))
            return current;
        if (current.Version != request.ExpectedVersion)
            throw new InvalidOperationException("The horizon setting changed since it was read. Reload it before deciding.");
        if (current.Status != IntercompanyObligationHorizonStatusDto.Proposed)
            throw new InvalidOperationException($"A {current.Status} horizon setting cannot be decided.");
        var now = _clock.GetUtcNow();
        switch (request.Action)
        {
            case IntercompanyObligationHorizonActionDto.Approve:
                if (string.Equals(current.Events[0].Actor, reviewer, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("A horizon change is approved by someone other than the person who proposed it.");
                var previous = Effective(await store.ListAsync(tenant, ct).ConfigureAwait(false));
                var approved = await store.AppendAsync(Next(current, IntercompanyObligationHorizonStatusDto.Active, request, reviewer, now,
                    request.Reason?.Trim() is { Length: > 0 } note ? Text(note, "A note") : null, DateOnly.FromDateTime(now.UtcDateTime)),
                    current.Version, ct).ConfigureAwait(false);
                if (previous is not null && previous.SettingId != approved.SettingId)
                    await store.AppendAsync(Next(previous, IntercompanyObligationHorizonStatusDto.Superseded,
                        request with { RequestId = Derived(request.RequestId) }, reviewer, now, $"Superseded by setting {approved.SettingId:D}.",
                        previous.ActiveFrom, IntercompanyObligationHorizonActionDto.Supersede), previous.Version, ct).ConfigureAwait(false);
                return approved;
            case IntercompanyObligationHorizonActionDto.Reject:
                return await store.AppendAsync(Next(current, IntercompanyObligationHorizonStatusDto.Rejected, request, reviewer, now,
                    Text(request.Reason, "A rejection reason")), current.Version, ct).ConfigureAwait(false);
            default:
                throw new ArgumentException("A horizon proposal is approved or rejected.");
        }
    }

    /// <summary>The most recently approved active setting; a superseded or rejected one never applies.</summary>
    public static IntercompanyObligationHorizonSettingDto? Effective(IEnumerable<IntercompanyObligationHorizonSettingDto> settings)
        => settings.Where(item => item.Status == IntercompanyObligationHorizonStatusDto.Active)
            .OrderByDescending(item => item.Events.Last(step => step.Action == IntercompanyObligationHorizonActionDto.Approve).RecordedAt)
            .ThenByDescending(item => item.SettingId).FirstOrDefault();

    private static IntercompanyObligationHorizonSettingDto Next(IntercompanyObligationHorizonSettingDto current,
        IntercompanyObligationHorizonStatusDto status, DecideIntercompanyObligationHorizonRequest request, string actor,
        DateTimeOffset at, string? reason, DateOnly? activeFrom = null, IntercompanyObligationHorizonActionDto? action = null) => current with
        {
            Version = current.Version + 1,
            Status = status,
            ActiveFrom = activeFrom ?? current.ActiveFrom,
            Events = [.. current.Events, new(Guid.NewGuid(), request.RequestId, action ?? request.Action, actor, at, reason)]
        };

    private static bool IsReplay(IntercompanyObligationHorizonSettingDto current, Guid requestId, IntercompanyObligationHorizonActionDto action)
    {
        if (current.Events.FirstOrDefault(item => item.RequestId == requestId) is not { } step)
            return false;
        return step.Action == action ? true
            : throw new InvalidOperationException("This request identity already recorded a different horizon step.");
    }

    private static Guid Derived(Guid requestId)
    {
        var bytes = requestId.ToByteArray();
        bytes[0] ^= 0x5a;
        return new Guid(bytes);
    }

    private static string Text(string? value, string label)
    {
        var text = value?.Trim() ?? string.Empty;
        return text.Length is > 0 and <= MaximumReasonLength
            ? text : throw new ArgumentException($"{label} of 1 to {MaximumReasonLength} characters is required.");
    }

    private static string Tenant(string tenantId) => string.IsNullOrWhiteSpace(tenantId) || tenantId.Trim().Equals("all", StringComparison.OrdinalIgnoreCase)
        ? throw new UnauthorizedAccessException("A single tenant scope is required.") : tenantId.Trim().ToLowerInvariant();

    private static string Actor(string actor) => string.IsNullOrWhiteSpace(actor)
        ? throw new UnauthorizedAccessException("An authenticated operator is required.") : actor.Trim();
}
