using System.Globalization;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Application.Subscriptions.HoldingsMigration;

/// <summary>
/// How a comparison decides that two source identifiers name the same instrument. The caller states it;
/// the reports never switch basis on their own.
/// </summary>
public enum ExchangeIdentityBasis
{
    /// <summary>Only the same identifier type and identifier match. A ticker never matches an ISIN.</summary>
    SourceIdentifiers,
    /// <summary>The Security Master's record of who held the identifier on the date each observation was made.</summary>
    SecurityMasterAsOf,
    /// <summary>
    /// As <see cref="SecurityMasterAsOf"/>; where no security is recorded for that date, today's holder is used
    /// and the identity is reported as an assumption. An identifier may have been reassigned since, so this is
    /// a choice the caller makes, never a silent fallback.
    /// </summary>
    SecurityMasterAsOfOrCurrent
}

public enum ExchangeIdentityStatus
{
    /// <summary>Exactly one security held the identifier on the observation date, or until that day began.</summary>
    Resolved,
    /// <summary>Nothing is recorded for the observation date; exactly one security holds the identifier today.</summary>
    AssumedFromCurrentRecord,
    /// <summary>Several securities claim the identifier; none is picked.</summary>
    Ambiguous,
    /// <summary>No security claims the identifier.</summary>
    NotFound,
    /// <summary>The identifier type does not name one security across sources (for example a provider symbol).</summary>
    Unsupported
}

/// <summary>How one source identifier was matched over the dates it was observed on.</summary>
public sealed record ExchangeIdentityLine(
    string IdentifierType,
    string Identifier,
    DateOnly FirstDate,
    DateOnly LastDate,
    ExchangeIdentityStatus Status,
    Guid? SecurityId,
    IReadOnlyList<Guid> CandidateSecurityIds);

/// <summary>Maps a source identifier observed on a date to the key a comparison groups by.</summary>
public sealed class ExchangeIdentityMap
{
    private readonly IReadOnlyDictionary<(string Type, string Id, DateOnly Date), Guid> _securities;

    internal ExchangeIdentityMap(
        ExchangeIdentityBasis basis, IReadOnlyDictionary<(string Type, string Id, DateOnly Date), Guid> securities, IReadOnlyList<ExchangeIdentityLine> lines)
    {
        Basis = basis;
        _securities = securities;
        Lines = lines;
    }

    public static ExchangeIdentityMap SourceOnly { get; } =
        new(ExchangeIdentityBasis.SourceIdentifiers, new Dictionary<(string, string, DateOnly), Guid>(), []);

    public ExchangeIdentityBasis Basis { get; }

    public IReadOnlyList<ExchangeIdentityLine> Lines { get; }

    public bool UsesSecurityMaster => Basis != ExchangeIdentityBasis.SourceIdentifiers;

    /// <summary>
    /// <c>SECURITY:{id}:{currency}</c> for a resolved identifier, otherwise the source key
    /// <c>{type}:{identifier}:{currency}</c>. Currency always stays part of the key.
    /// </summary>
    public string Key(string? type, string? id, string? currency, DateOnly date)
        => type is not null && id is not null && _securities.TryGetValue((type, id, date), out var security)
            ? $"SECURITY:{security:D}:{currency}"
            : SourceKey(type, id, currency);

    /// <summary>The security that held the identifier on that date, or null when none was resolved.</summary>
    public Guid? SecurityId(string? type, string? id, DateOnly date)
        => type is not null && id is not null && _securities.TryGetValue((type, id, date), out var security) ? security : null;

    public static string SourceKey(string? type, string? id, string? currency) => $"{type}:{id}:{currency}";

    /// <summary>What the reader of a report must know about how instruments were matched.</summary>
    internal IEnumerable<string> Notes()
    {
        if (!UsesSecurityMaster)
        {
            yield return "Instruments are matched by identifier type, identifier and currency; no cross-identifier crosswalk is applied.";
            yield break;
        }
        yield return "Instruments are matched through the Security Master as of each observation's date, and by currency. Unresolved identifiers are matched only with the same identifier.";
        var assumed = Lines.Count(l => l.Status == ExchangeIdentityStatus.AssumedFromCurrentRecord);
        if (assumed > 0)
            yield return $"{assumed} identifiers have no recorded holder on the observation date and are assumed to name the security that holds them today. If one was reassigned since, its line is wrong.";
        var open = Lines.Count(l => l.SecurityId is null);
        if (open > 0)
            yield return $"{open} identifiers were not resolved, so a difference on their lines can be an identity gap rather than missing activity.";
    }
}

/// <summary>
/// Resolves source identifiers through the Security Master's canonical resolver. Read-only: it proposes no
/// mapping, never picks one of several claimants and never compares names or quantities.
/// </summary>
internal static class ExchangeIdentityResolver
{
    /// <summary>Distinct identifier-and-date lookups one comparison may make.</summary>
    public const int MaxLookups = 5_000;

    public static async Task<ExchangeIdentityMap> ResolveAsync(
        ISecurityResolver? securities, ExchangeIdentityBasis basis,
        IEnumerable<(string? Type, string? Id, DateOnly Date)> observations, CancellationToken ct)
    {
        if (!Enum.IsDefined(basis))
            throw new ArgumentException("State the identity basis (SourceIdentifiers, SecurityMasterAsOf or SecurityMasterAsOfOrCurrent).");
        if (basis == ExchangeIdentityBasis.SourceIdentifiers)
            return ExchangeIdentityMap.SourceOnly;
        if (securities is null)
            throw new InvalidOperationException("This host has no Security Master, so identifiers can only be matched as the source wrote them (SourceIdentifiers).");
        var distinct = observations.Where(o => o.Type is not null && o.Id is not null).Select(o => (Type: o.Type!, Id: o.Id!, o.Date)).Distinct()
            .OrderBy(o => o.Type, StringComparer.Ordinal).ThenBy(o => o.Id, StringComparer.Ordinal).ThenBy(o => o.Date).ToArray();
        if (distinct.Length > MaxLookups)
            throw new ArgumentException(string.Create(CultureInfo.InvariantCulture,
                $"The comparison needs {distinct.Length} dated identity lookups; at most {MaxLookups} are made. Compare a shorter window."));

        var resolved = new Dictionary<(string, string, DateOnly), Guid>();
        var outcomes = new List<(string Type, string Id, DateOnly Date, ExchangeIdentityStatus Status, SecurityCanonicalResolution Resolution)>(distinct.Length);
        foreach (var observation in distinct)
        {
            ct.ThrowIfCancellationRequested();
            var (status, resolution) = await ResolveOneAsync(securities, basis, observation.Type, observation.Id, observation.Date, ct);
            if (resolution.SecurityId is { } security)
                resolved[observation] = security;
            outcomes.Add((observation.Type, observation.Id, observation.Date, status, resolution));
        }
        var lines = outcomes.GroupBy(o => (o.Type, o.Id, o.Status, o.Resolution.SecurityId))
            .Select(g => new ExchangeIdentityLine(g.Key.Type, g.Key.Id, g.Min(o => o.Date), g.Max(o => o.Date), g.Key.Status, g.Key.SecurityId,
                g.SelectMany(o => o.Resolution.CandidateSecurityIds).Distinct().Order().ToArray()))
            .OrderBy(l => l.IdentifierType, StringComparer.Ordinal).ThenBy(l => l.Identifier, StringComparer.Ordinal).ThenBy(l => l.FirstDate).ToArray();
        return new ExchangeIdentityMap(basis, resolved, lines);
    }

    private static async Task<(ExchangeIdentityStatus, SecurityCanonicalResolution)> ResolveOneAsync(
        ISecurityResolver securities, ExchangeIdentityBasis basis, string type, string id, DateOnly date, CancellationToken ct)
    {
        // Letters only: Enum.TryParse would otherwise accept a number as an identifier kind.
        if (!type.All(char.IsAsciiLetter) || !Enum.TryParse<SecurityIdentifierKind>(type, ignoreCase: true, out var kind)
            || SecurityIdentifierNormalizer.IsProviderScoped(kind) || SecurityIdentifierNormalizer.IsExcludedFromAmbiguityPairing(kind))
            return (ExchangeIdentityStatus.Unsupported, SecurityCanonicalResolution.NotFound);

        // Observations carry a date, not a time. Identifier validity normally starts at midnight, in UTC or in a market's
        // local time; noon UTC falls after either, so a change effective that day is already in force.
        var noon = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        var found = await ClaimAsync(securities, kind, id, noon, ct);
        // A symbol change is booked on the day it takes effect, with one row still naming the identifier that just ended.
        if (found.Status == SecurityResolutionStatus.NotFound && date > DateOnly.MinValue)
            found = await ClaimAsync(securities, kind, id, noon.AddDays(-1), ct);
        var status = ExchangeIdentityStatus.Resolved;
        if (found.Status == SecurityResolutionStatus.NotFound && basis == ExchangeIdentityBasis.SecurityMasterAsOfOrCurrent)
        {
            found = await ClaimAsync(securities, kind, id, DateTimeOffset.UtcNow, ct);
            status = ExchangeIdentityStatus.AssumedFromCurrentRecord;
        }
        return found.Status switch
        {
            SecurityResolutionStatus.Resolved => (status, found),
            SecurityResolutionStatus.Ambiguous => (ExchangeIdentityStatus.Ambiguous, found),
            _ => (ExchangeIdentityStatus.NotFound, SecurityCanonicalResolution.NotFound)
        };
    }

    /// <summary>
    /// Every claimant counts, retired securities included: a historical row may belong to one, so preferring the
    /// active claimant would guess. Only a single claimant is then followed to the security it was merged into.
    /// </summary>
    private static async Task<SecurityCanonicalResolution> ClaimAsync(
        ISecurityResolver securities, SecurityIdentifierKind kind, string id, DateTimeOffset asOf, CancellationToken ct)
    {
        var claim = await securities.ResolveCanonicalAsync(new ResolveSecurityRequest(kind, id, null, asOf, ActiveOnly: false), ct);
        if (claim.Status != SecurityResolutionStatus.Resolved)
            return claim;
        var active = await securities.ResolveCanonicalAsync(new ResolveSecurityRequest(kind, id, null, asOf, ActiveOnly: true), ct);
        return active.Status == SecurityResolutionStatus.Resolved ? active : claim;
    }
}

/// <summary>Units one side states for one instrument, and the source keys they were stated under.</summary>
internal sealed record ExchangePosition(decimal Quantity, IReadOnlyList<string> SourceKeys)
{
    public static IReadOnlyDictionary<string, ExchangePosition> Group(HoldingsControlTotals totals, ExchangeIdentityMap identities, DateOnly date)
        => totals.Instruments.GroupBy(i => identities.Key(i.InstrumentIdType, i.InstrumentId, i.Currency, date), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => new ExchangePosition(g.Sum(i => i.Quantity),
                g.Select(i => i.InstrumentKey).Order(StringComparer.Ordinal).ToArray()), StringComparer.Ordinal);

    /// <summary>
    /// One snapshot that lists a security under two identifiers may hold it twice or list it twice; which one
    /// cannot be told from the file, so the line is not comparable.
    /// </summary>
    public static string? RepeatNote(params (string Side, ExchangePosition? Position)[] sides)
    {
        var repeated = sides.Where(s => s.Position is { SourceKeys.Count: > 1 }).ToArray();
        return repeated.Length == 0 ? null : string.Join(" ", repeated.Select(s =>
            $"The {s.Side} lists this security under {s.Position!.SourceKeys.Count} identifiers ({string.Join(", ", s.Position.SourceKeys)}); it may be held twice or listed twice, so the quantities are not compared."));
    }
}
