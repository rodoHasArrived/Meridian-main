using System.Text.Json;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>A security's full economic state as it applied at <see cref="ValidAt"/>, as known at <see cref="KnownAt"/>.</summary>
public sealed record SecurityTermsAsOf(
    Guid SecurityId,
    DateTimeOffset ValidAt,
    DateTimeOffset KnownAt,
    long StreamVersion,
    DateTimeOffset AssertedValidFrom,
    DateTimeOffset RecordedAt,
    SecurityEconomicDefinitionRecord Definition);

/// <summary>
/// ADR-034 bitemporal term reads (review E1 / #3662 Phase 7, owner decision 2026-11-25: full valid time).
/// Every economic event is a full-state assertion that holds from its valid-from (the request's intended
/// effective date, or the state's own effective-from on events written before ADR-034) until the next
/// later valid-from. Recording time is the event timestamp. "Terms valid at V as known at T" is the event
/// recorded by T with the latest valid-from not after V; equal valid-froms resolve to the later recording,
/// so a back-dated correction recorded later wins for the dates it covers without rewriting history.
/// Events that change only identifiers or display data assert no terms and never bound another event's
/// (<see cref="SecurityTermsValidTime.Place"/>).
/// </summary>
public sealed class SecurityMasterValidTimeQuery : ISecurityTermsValidTimeReader
{
    private readonly ISecurityMasterEventStore _events;

    public SecurityMasterValidTimeQuery(ISecurityMasterEventStore events)
    {
        _events = events ?? throw new ArgumentNullException(nameof(events));
    }

    public async Task<SecurityTermsAsOf?> GetAsync(
        Guid securityId,
        DateTimeOffset validAt,
        DateTimeOffset? knownAt = null,
        CancellationToken ct = default)
    {
        var asKnownAt = knownAt ?? DateTimeOffset.UtcNow;
        var events = await _events.LoadAsync(securityId, ct).ConfigureAwait(false);
        return SelectAsOf(securityId, events, validAt, asKnownAt);
    }

    internal static SecurityTermsAsOf? SelectAsOf(Guid securityId, IReadOnlyList<SecurityMasterEventEnvelope> events,
        DateTimeOffset validAt, DateTimeOffset asKnownAt)
    {
        var known = DecodeKnown(securityId, events, asKnownAt);
        var governing = SecurityTermsValidTime.Place(known)
            .Where(placement => placement.Assertion is { Governs: true } && placement.Event.ValidFrom <= validAt)
            .MaxBy(static placement => placement.Event.ValidFrom);
        return governing is null
            ? null
            : new SecurityTermsAsOf(
                securityId, validAt, asKnownAt, governing.Event.StreamVersion, governing.Event.ValidFrom, governing.Event.RecordedAt,
                SecurityTermsValidTime.WithIdentityAt(governing.Definition, known, validAt.AddTicks(1)));
    }

    // Walk V = T, unlike GetTimelineAsync which fixes T for the entire timeline.
    // A correction can first affect replay once both dates have arrived. An older
    // valid-from cannot displace a newer period even when recorded later.
    internal static IEnumerable<SecurityTermsAsOf> ReplayChanges(
        Guid securityId, IReadOnlyList<SecurityMasterEventEnvelope> events, DateTimeOffset through, CancellationToken ct)
    {
        var known = DecodeKnown(securityId, events, through).Where(item => item.ValidFrom <= through).ToArray();
        SecurityTermsEventPlacement? previous = null;
        // An event can first matter once it has been recorded and its valid-from has arrived.
        foreach (var at in known.Select(static item => item.ValidFrom > item.RecordedAt ? item.ValidFrom : item.RecordedAt).Distinct().Order())
        {
            ct.ThrowIfCancellationRequested();
            var governing = SecurityTermsValidTime.Place(known.Where(item => item.RecordedAt <= at))
                .Where(placement => placement.Assertion is { Governs: true } && placement.Event.ValidFrom <= at)
                .MaxBy(static placement => placement.Event.ValidFrom);
            if (governing is null
                || (previous is not null && previous.Event.StreamVersion == governing.Event.StreamVersion
                    && SecurityTermsValidTime.EconomicallyEqual(previous.Definition, governing.Definition)))
                continue;
            previous = governing;
            yield return new SecurityTermsAsOf(
                securityId, at, at, governing.Event.StreamVersion, governing.Event.ValidFrom, governing.Event.RecordedAt, governing.Definition);
        }
    }

    /// <inheritdoc />
    public async Task<SecurityTermsValidTimeSegment?> GetValidAtAsync(
        Guid securityId,
        DateTimeOffset validAt,
        DateTimeOffset? knownAt = null,
        CancellationToken ct = default)
    {
        // The governing segment covering V is exactly the event GetAsync selects: the latest governing
        // valid-from not after V, equal valid-froms already resolved to the later recording. Its
        // identifiers are those known for the whole segment; GetAsync reads them at V.
        var timeline = await GetTimelineAsync(securityId, knownAt, ct).ConfigureAwait(false);
        return timeline.LastOrDefault(segment => segment.ValidFrom <= validAt);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SecurityTermsValidTimeSegment>> GetTimelineAsync(
        Guid securityId,
        DateTimeOffset? knownAt = null,
        CancellationToken ct = default)
    {
        var asKnownAt = knownAt ?? DateTimeOffset.UtcNow;
        var events = await _events.LoadAsync(securityId, ct).ConfigureAwait(false);
        var known = DecodeKnown(securityId, events, asKnownAt);
        var placements = SecurityTermsValidTime.Place(known);
        return placements
            .Where(static placement => placement.Assertion is { Governs: true })
            .OrderBy(static placement => placement.Event.ValidFrom)
            .Select(placement => new SecurityTermsValidTimeSegment(
                securityId,
                placement.Event.StreamVersion,
                placement.Event.RecordedAt,
                placement.Event.ValidFrom,
                placement.Assertion!.ValidTo,
                SecurityTermsValidTime.WithIdentityAt(placement.Definition, known, placement.Assertion.ValidTo))
            {
                Kind = placement.Kind,
                RecordedStreamVersion = placements
                    .Where(other => other.Kind == SecurityTermsEventKind.IdentityOnly
                        && other.Event.StreamVersion > placement.Event.StreamVersion
                        && SecurityTermsValidTime.EconomicallyEqual(other.Definition, placement.Definition))
                    .Select(static other => other.Event.StreamVersion)
                    .DefaultIfEmpty(placement.Event.StreamVersion)
                    .Max()
            })
            .ToArray();
    }

    /// <summary>Select and validate the same economic revision for historical valuation and comparison.</summary>
    internal static SecurityTermsValidTimeSegment? GoverningPeriod(IReadOnlyList<SecurityTermsValidTimeSegment> periods,
        Guid securityId, DateTimeOffset asOf, DateTimeOffset knownAt)
    {
        var segment = periods.SingleOrDefault(period => period.Covers(asOf));
        if (segment is not null && (segment.SecurityId != securityId || segment.Definition.SecurityId != segment.SecurityId
            || segment.Definition.Version != segment.StreamVersion || segment.RecordedAt > knownAt))
        {
            throw new InvalidOperationException(
                $"The retained terms for security '{securityId:D}' at stream version {segment.StreamVersion} do not match the requested identity, revision or knowledge cutoff.");
        }
        return segment;
    }

    private static SecurityTermsEvent[] DecodeKnown(
        Guid securityId, IReadOnlyList<SecurityMasterEventEnvelope> events, DateTimeOffset knownAt)
        => events
            .Where(item => item.EventTimestamp <= knownAt)
            .Select(item =>
            {
                var definition = Decode(securityId, item);
                return new SecurityTermsEvent(
                    item.StreamVersion, item.EventTimestamp, ReadValidFrom(item.Metadata) ?? definition.EffectiveFrom, definition);
            })
            .ToArray();

    private static SecurityEconomicDefinitionRecord Decode(Guid securityId, SecurityMasterEventEnvelope @event)
    {
        try
        {
            return SecurityMasterMapping.FromEventEnvelope(@event);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or JsonException)
        {
            // An event this node cannot replay is not silently skipped: valid-time reads refuse
            // exactly as replay does.
            throw new InvalidOperationException(
                $"Event {@event.StreamVersion} of security '{securityId:D}' cannot be replayed for a valid-time read: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// The economic definition of a valid-time segment as the detail shape cash-flow and accounting
    /// readers consume: the same conversion an as-of rebuild applies to a replayed event.
    /// </summary>
    public static SecurityDetailDto ToDetail(SecurityEconomicDefinitionRecord definition)
        => SecurityMasterMapping.ToDetail(SecurityEconomicDefinitionAdapter.ToProjection(definition));

    internal static DateTimeOffset? ReadValidFrom(JsonElement metadata) => SecurityTermsValidTime.ReadValidFrom(metadata);
}
