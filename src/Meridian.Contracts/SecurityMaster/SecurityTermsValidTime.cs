using System.Globalization;
using System.Text.Json;

namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// One economic event's place on the ADR-034 valid-time axis: it asserts the security's full state
/// over <c>[ValidFrom, ValidTo)</c>, or never governs when a later recording with the same valid-from
/// replaced it (<see cref="SupersededByStreamVersion"/>).
/// </summary>
public sealed record SecurityValidTimeAssertion(
    long StreamVersion,
    DateTimeOffset RecordedAt,
    DateTimeOffset ValidFrom,
    DateTimeOffset? ValidTo,
    long? SupersededByStreamVersion)
{
    /// <summary>True when the assertion governs some period (no later recording replaced it).</summary>
    public bool Governs => SupersededByStreamVersion is null;
}

/// <summary>
/// One governing period of a security's terms: the full economic state that applied over
/// <c>[ValidFrom, ValidTo)</c>, as known at the time of the read.
/// </summary>
public sealed record SecurityTermsValidTimeSegment(
    Guid SecurityId,
    long StreamVersion,
    DateTimeOffset RecordedAt,
    DateTimeOffset ValidFrom,
    DateTimeOffset? ValidTo,
    SecurityEconomicDefinitionRecord Definition)
{
    /// <summary>
    /// The latest recorded version whose economics are these terms: <see cref="StreamVersion"/>, or a
    /// later identity-only event that carried them unchanged. A reader that pins "the recorded version"
    /// (the bond workflow does) uses this; <see cref="StreamVersion"/> names the event that asserted the terms.
    /// </summary>
    public long RecordedStreamVersion { get; init; } = StreamVersion;

    /// <summary>
    /// Whether the period starts with asserted terms, or only with a status change that carries the terms
    /// already governing its date.
    /// </summary>
    public SecurityTermsEventKind Kind { get; init; } = SecurityTermsEventKind.Terms;

    /// <summary>True when <paramref name="instant"/> falls inside <c>[ValidFrom, ValidTo)</c>.</summary>
    public bool Covers(DateTimeOffset instant) => instant >= ValidFrom && (ValidTo is not { } end || instant < end);
}

/// <summary>
/// ADR-034 bitemporal term reads for consumers outside the application layer. "Terms valid at V as
/// known at T" is the event recorded by T with the latest valid-from not after V; equal valid-froms
/// resolve to the later recording.
/// </summary>
public interface ISecurityTermsValidTimeReader
{
    /// <summary>The terms that applied at <paramref name="validAt"/>, as known at <paramref name="knownAt"/> (default now); null before the first valid-from.</summary>
    Task<SecurityTermsValidTimeSegment?> GetValidAtAsync(
        Guid securityId,
        DateTimeOffset validAt,
        DateTimeOffset? knownAt = null,
        CancellationToken ct = default);

    /// <summary>Every governing period of the security's terms, ordered by valid-from, as known at <paramref name="knownAt"/> (default now).</summary>
    Task<IReadOnlyList<SecurityTermsValidTimeSegment>> GetTimelineAsync(
        Guid securityId,
        DateTimeOffset? knownAt = null,
        CancellationToken ct = default);
}

/// <summary>What one recorded event says on the ADR-034 valid-time axis.</summary>
public enum SecurityTermsEventKind
{
    /// <summary>
    /// The event asserts terms from its valid-from: the first event, one whose economics differ from the
    /// event recorded before it, or one that changes nothing at all (a deliberate restatement of the same
    /// terms from another date).
    /// </summary>
    Terms,

    /// <summary>
    /// The event changes the security's status and no terms. It bounds the period before it, but carries
    /// the terms that govern its date rather than asserting the ones it was recorded with.
    /// </summary>
    Lifecycle,

    /// <summary>The event changes only identifiers or display data, so it asserts no terms.</summary>
    IdentityOnly
}

/// <summary>One recorded event, decoded, with its asserted valid-from.</summary>
public sealed record SecurityTermsEvent(
    long StreamVersion,
    DateTimeOffset RecordedAt,
    DateTimeOffset ValidFrom,
    SecurityEconomicDefinitionRecord Definition);

/// <summary>
/// An event's place on the valid-time axis. <see cref="Assertion"/> is null for an identity-only event,
/// which has no period of its own. <see cref="Definition"/> is the state that applies over the period.
/// </summary>
public sealed record SecurityTermsEventPlacement(
    SecurityTermsEvent Event,
    SecurityTermsEventKind Kind,
    SecurityValidTimeAssertion? Assertion,
    SecurityEconomicDefinitionRecord Definition);

/// <summary>The ADR-034 valid-time rule, shared by every reader so they cannot disagree.</summary>
public static class SecurityTermsValidTime
{
    /// <summary>The recorded valid-from in an event's metadata, or null on events written before ADR-034.</summary>
    public static DateTimeOffset? ReadValidFrom(JsonElement metadata)
        => metadata.ValueKind == JsonValueKind.Object
           && metadata.TryGetProperty(SecurityMasterEventPayloads.ValidFromMetadataKey, out var value)
           && value.ValueKind == JsonValueKind.String
           && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;

    /// <summary>
    /// True when two states carry the same economics (asset class, currency, common, economic and retained
    /// asset-specific terms). An amendment that only changed identifiers or display data is economically
    /// equal to its predecessor, so it does not start a new economic period.
    /// </summary>
    public static bool EconomicallyEqual(SecurityEconomicDefinitionRecord left, SecurityEconomicDefinitionRecord right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return string.Equals(left.AssetClass, right.AssetClass, StringComparison.Ordinal)
               && string.Equals(left.Currency, right.Currency, StringComparison.Ordinal)
               && CommonTermsEqual(left.CommonTerms, right.CommonTerms)
               && JsonEqual(left.EconomicTerms, right.EconomicTerms)
               && JsonEqual(left.LegacyAssetSpecificTerms, right.LegacyAssetSpecificTerms);
    }

    // The common-terms document repeats the display name, which is display data and not a term.
    private static bool CommonTermsEqual(JsonElement left, JsonElement right)
    {
        if (JsonElement.DeepEquals(left, right))
            return true;
        if (left.ValueKind != JsonValueKind.Object || right.ValueKind != JsonValueKind.Object)
            return false;

        static Dictionary<string, JsonElement> Terms(JsonElement common) => common.EnumerateObject()
            .Where(static property => !property.NameEquals("displayName"))
            .GroupBy(static property => property.Name, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.Last().Value, StringComparer.Ordinal);

        var leftTerms = Terms(left);
        var rightTerms = Terms(right);
        return leftTerms.Count == rightTerms.Count
               && leftTerms.All(term => rightTerms.TryGetValue(term.Key, out var other) && JsonElement.DeepEquals(term.Value, other));
    }

    private static bool JsonEqual(JsonElement? left, JsonElement? right)
        => (left, right) switch
        {
            (null, null) => true,
            ({ } l, { } r) => JsonElement.DeepEquals(l, r),
            _ => false
        };

    /// <summary>
    /// Places each event on the valid-time axis. For each distinct valid-from, the latest recording
    /// (highest stream version) governs and earlier recordings at that valid-from are superseded by it.
    /// A governing assertion holds until the next later governing valid-from.
    /// </summary>
    public static IReadOnlyList<SecurityValidTimeAssertion> Assign(
        IEnumerable<(long StreamVersion, DateTimeOffset RecordedAt, DateTimeOffset ValidFrom)> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        var all = events.ToArray();
        var winners = all
            .GroupBy(static item => item.ValidFrom)
            .Select(static group => group.MaxBy(static item => item.StreamVersion))
            .OrderBy(static item => item.ValidFrom)
            .ToArray();
        var winnerByValidFrom = winners.ToDictionary(static item => item.ValidFrom, static item => item.StreamVersion);
        var nextValidFrom = new Dictionary<DateTimeOffset, DateTimeOffset?>();
        for (var index = 0; index < winners.Length; index++)
        {
            nextValidFrom[winners[index].ValidFrom] = index + 1 < winners.Length ? winners[index + 1].ValidFrom : null;
        }

        return all
            .OrderBy(static item => item.StreamVersion)
            .Select(item =>
            {
                var winner = winnerByValidFrom[item.ValidFrom];
                return winner == item.StreamVersion
                    ? new SecurityValidTimeAssertion(item.StreamVersion, item.RecordedAt, item.ValidFrom, nextValidFrom[item.ValidFrom], null)
                    : new SecurityValidTimeAssertion(item.StreamVersion, item.RecordedAt, item.ValidFrom, null, winner);
            })
            .ToArray();
    }

    /// <summary>
    /// Classifies an event against the one recorded immediately before it. Every event stores the whole
    /// state it was recorded with, so an identifier change also stores a coupon; only the difference says
    /// whether the event meant to assert it.
    /// </summary>
    public static SecurityTermsEventKind Classify(
        SecurityEconomicDefinitionRecord? previous, SecurityEconomicDefinitionRecord current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (previous is null || !EconomicallyEqual(previous, current))
            return SecurityTermsEventKind.Terms;
        if (previous.Status != current.Status || previous.EffectiveTo != current.EffectiveTo)
            return SecurityTermsEventKind.Lifecycle;
        return !string.Equals(previous.DisplayName, current.DisplayName, StringComparison.Ordinal)
               || !previous.Identifiers.ToHashSet().SetEquals(current.Identifiers)
            ? SecurityTermsEventKind.IdentityOnly
            : SecurityTermsEventKind.Terms;
    }

    /// <summary>
    /// Places every event on the valid-time axis. Identity-only events are off it, so an identifier change
    /// neither ends an earlier correction nor carries a newer coupon back to its own date. A lifecycle event
    /// keeps its boundary and takes the terms the other events assert for that date.
    /// </summary>
    public static IReadOnlyList<SecurityTermsEventPlacement> Place(IEnumerable<SecurityTermsEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        var classified = new List<(SecurityTermsEvent Event, SecurityTermsEventKind Kind)>();
        SecurityEconomicDefinitionRecord? previous = null;
        foreach (var item in events.OrderBy(static item => item.StreamVersion))
        {
            classified.Add((item, Classify(previous, item.Definition)));
            previous = item.Definition;
        }

        var assertions = Assign(classified
                .Where(static item => item.Kind != SecurityTermsEventKind.IdentityOnly)
                .Select(static item => (item.Event.StreamVersion, item.Event.RecordedAt, item.Event.ValidFrom)))
            .ToDictionary(static assertion => assertion.StreamVersion);
        return classified
            .Select(item => new SecurityTermsEventPlacement(
                item.Event,
                item.Kind,
                assertions.GetValueOrDefault(item.Event.StreamVersion),
                item.Kind == SecurityTermsEventKind.Lifecycle
                    ? WithTermsOf(item.Event.Definition, GoverningAt(classified
                        .Where(static candidate => candidate.Kind == SecurityTermsEventKind.Terms)
                        .Select(static candidate => candidate.Event), item.Event.ValidFrom)?.Definition)
                    : item.Event.Definition))
            .ToArray();
    }

    /// <summary>The event with the latest valid-from not after <paramref name="validAt"/>; equal valid-froms resolve to the later recording.</summary>
    public static SecurityTermsEvent? GoverningAt(IEnumerable<SecurityTermsEvent> events, DateTimeOffset validAt)
        => events.Where(item => item.ValidFrom <= validAt)
            .OrderBy(static item => item.ValidFrom)
            .ThenBy(static item => item.StreamVersion)
            .LastOrDefault();

    /// <summary>
    /// <paramref name="definition"/> with the identifiers and display name known for <paramref name="before"/>
    /// (null for the open end). Identity-only events are off the terms axis, so a period's identity is read
    /// separately from its terms; each identifier still carries its own validity dates.
    /// </summary>
    public static SecurityEconomicDefinitionRecord WithIdentityAt(
        SecurityEconomicDefinitionRecord definition, IEnumerable<SecurityTermsEvent> events, DateTimeOffset? before)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(events);
        var identity = GoverningAt(events, before is { } end ? end.AddTicks(-1) : DateTimeOffset.MaxValue);
        return identity is null
            ? definition
            : definition with { Identifiers = identity.Definition.Identifiers, DisplayName = identity.Definition.DisplayName };
    }

    private static SecurityEconomicDefinitionRecord WithTermsOf(
        SecurityEconomicDefinitionRecord state, SecurityEconomicDefinitionRecord? terms)
        => terms is null ? state : state with
        {
            AssetClass = terms.AssetClass,
            AssetFamily = terms.AssetFamily,
            SubType = terms.SubType,
            TypeName = terms.TypeName,
            IssuerType = terms.IssuerType,
            RiskCountry = terms.RiskCountry,
            Currency = terms.Currency,
            Classification = terms.Classification,
            CommonTerms = terms.CommonTerms,
            EconomicTerms = terms.EconomicTerms,
            LegacyAssetClass = terms.LegacyAssetClass,
            LegacyAssetSpecificTerms = terms.LegacyAssetSpecificTerms
        };
}
