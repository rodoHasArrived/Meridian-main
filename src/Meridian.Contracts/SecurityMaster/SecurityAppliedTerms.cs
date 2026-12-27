using System.Text.Json.Serialization;
using Meridian.Contracts.Backtesting;

namespace Meridian.Contracts.SecurityMaster;

/// <summary>How terms that were not recorded by a replay's date were obtained.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SecurityAppliedTermsBasis>))]
public enum SecurityAppliedTermsBasis
{
    /// <summary>The recorded event that governs the date on the valid-time axis.</summary>
    ValidTime,

    /// <summary>
    /// No dated history could be read, so today's definition was used because it already claimed to
    /// apply on the date. A term changed since then is not visible.
    /// </summary>
    CurrentDefinition,

    /// <summary>
    /// Every recorded term starts after the date, because the security was loaded later and dated from the
    /// load. Its earliest recorded definition was used. What applied on the date is not recorded.
    /// </summary>
    EarliestRecorded
}

/// <summary>
/// One governing period of a security's terms, in the detail shape replay and screening consume.
/// <see cref="RecordedAt"/> is null when the source cannot say when the terms were recorded.
/// </summary>
public sealed record SecurityAppliedTerms(
    SecurityDetailDto Security,
    TradingParametersDto? TradingParameters,
    DateTimeOffset AppliesFrom,
    DateTimeOffset? RecordedAt,
    SecurityAppliedTermsBasis Basis = SecurityAppliedTermsBasis.ValidTime)
{
    /// <summary>
    /// The latest recorded version whose economics are these terms; the detail's own version names the
    /// event that asserted them. Readers that pin "the recorded version" compare with this one.
    /// </summary>
    public long RecordedVersion { get; init; } = Security.Version;
}

/// <summary>Reads the terms that applied, on both named clocks.</summary>
public interface ISecurityAppliedTermsReader
{
    /// <summary>
    /// Every governing period that starts by <paramref name="through"/>, oldest first, using what was
    /// recorded by <paramref name="knownOn"/>. The last one applies at <paramref name="through"/>.
    /// Empty when the security had no terms yet.
    /// </summary>
    Task<IReadOnlyList<SecurityAppliedTerms>> GetAppliedTermsAsync(
        Guid securityId, AppliedOn through, KnownOn knownOn, CancellationToken ct = default);
}

/// <summary>
/// What a ticker named in a replay window, and the terms to replay it on. Exactly one of these holds: the
/// replay is refused (<see cref="Refusal"/>), the security is known (<see cref="Security"/>), it is recorded
/// but nobody can say whose the ticker was (<see cref="OwnerUnknown"/>), or the ticker is not recorded.
/// </summary>
public sealed record ReplaySecurityResolution
{
    public SecurityDetailDto? Security { get; init; }

    /// <summary>The terms used, oldest period first, when they were recorded only after the date; otherwise empty.</summary>
    public IReadOnlyList<SecurityAppliedTerms> RecordedLater { get; init; } = [];

    /// <summary>
    /// Set when no recorded window covers the replay. The security is the only one ever recorded with the
    /// ticker, and this is the first day it is recorded with it.
    /// </summary>
    public DateTimeOffset? TickerRecordedFrom { get; init; }

    /// <summary>Why no replay may run.</summary>
    public string? Refusal { get; init; }

    /// <summary>The security a refusal is about, when it is one.</summary>
    public Guid? RefusedSecurityId { get; init; }

    /// <summary>
    /// Why a recorded ticker is replayed as plain shares: no security held it in the window for certain, and
    /// every one that ever did is a share or a fund.
    /// </summary>
    public string? OwnerUnknown { get; init; }

    /// <summary>What a run retains about terms recorded later, or null when they were recorded in time.</summary>
    public ReplayTermsRecordedLater? Evidence => RecordedLater is [.., var terms]
        ? new(terms.Basis, terms.AppliesFrom, terms.RecordedAt) { TickerRecordedFrom = TickerRecordedFrom }
        : null;
}

/// <summary>
/// The one rule for replaying dates before a security was loaded. An as-of identifier lookup then finds
/// nothing usable. Every replay path resolves that case here, so the engine, its corporate actions and its
/// preflight cannot disagree.
/// </summary>
public static class SecurityReplayTerms
{
    /// <summary>The only security that carried <paramref name="ticker"/> in the window; null for none, several, or a point-only reader.</summary>
    public static async Task<SecurityIdentityClaim?> FindSoleOwnerAsync(
        ISecurityIdentityQueryService identities, string ticker, AppliedOn from, AppliedOn through, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(identities);
        return await identities.FindTickerOwnersAsync(ticker, from.Instant, through.Instant, ct).ConfigureAwait(false) is [var owner]
            ? owner
            : null;
    }

    /// <summary>
    /// The security to treat as the owner when nobody is recorded with <paramref name="ticker"/> by
    /// <paramref name="through"/>: the only one ever recorded with it, from a later day. A bulk import or a feed
    /// dates an identifier from its load, so that day says nothing about earlier years. Null when several
    /// securities claim the ticker, when it was given up before, or when a rename brought it later: then the
    /// record says, or leaves open, that somebody else held it.
    /// </summary>
    public static async Task<(SecurityIdentityClaim Owner, DateTimeOffset RecordedFrom)?> FindAssumedOwnerAsync(
        ISecurityIdentityQueryService identities, string ticker, AppliedOn through, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(identities);
        return await identities.FindClaimWindowsAsync(SecurityIdentifierKind.Ticker, ticker, ct).ConfigureAwait(false) is { } windows
            && SecurityIdentityClaims.RecordedOnlyAfter(windows, through.Instant) is { } assumed
                ? (assumed.Claim, assumed.From)
                : null;
    }

    /// <summary>The same assumption for a caller that has only a resolver.</summary>
    public static async Task<Guid?> FindAssumedOwnerAsync(
        ISecurityResolver resolver, string ticker, AppliedOn through, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        return await resolver.FindClaimWindowsAsync(SecurityIdentifierKind.Ticker, ticker, ct).ConfigureAwait(false) is { } windows
            ? SecurityIdentityClaims.RecordedOnlyAfter(windows, through.Instant)?.Claim.SecurityId
            : null;
    }

    /// <summary>
    /// Settles what <paramref name="symbol"/> was, from the two lookups every replay path makes.
    /// </summary>
    /// <param name="owners">Who carried the ticker from <paramref name="from"/> through <paramref name="through"/>; null for a point-only reader.</param>
    /// <param name="found">The as-of identifier lookup's answer at <paramref name="appliedOn"/>.</param>
    /// <param name="requireRecordedByThen">Refuse terms that were not recorded by <paramref name="appliedOn"/>.</param>
    public static async Task<ReplaySecurityResolution> ResolveAsync(
        ISecurityIdentityQueryService identities, ISecurityMasterQueryService? master, string symbol,
        AppliedOn from, AppliedOn through, AppliedOn appliedOn, KnownOn knownOn,
        IReadOnlyList<SecurityIdentityClaim>? owners, SecurityDetailDto? found, bool requireRecordedByThen = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(identities);
        master ??= identities as ISecurityMasterQueryService;
        if (owners is null)
            return new() { Security = found };

        if (owners is [var owner])
        {
            if (found?.SecurityId == owner.SecurityId)
                return new() { Security = found };
            // The identifier lookup answers for one day. On that day the ticker may be nobody's, or a security
            // that took it later may answer instead, so the window's owner is read by its own id.
            if (master is not null)
            {
                if (await master.GetByIdAsOfAsync(owner.SecurityId, appliedOn.Instant, ct).ConfigureAwait(false) is { } inTime)
                    return new() { Security = inTime };
            }
            else if (found is not null)
            {
                return Refused(found.SecurityId, UnclaimedReason(symbol, found.SecurityId));
            }

            return await RecordedLaterAsync(owner.SecurityId, null).ConfigureAwait(false);
        }

        if (found is not null && owners.Count > 0)
            return new() { Security = found };

        var claimants = owners.Count > 0
            ? owners
            : SecurityIdentityClaims.AtAnyTime(await identities.FindClaimWindowsAsync(SecurityIdentifierKind.Ticker, symbol, ct).ConfigureAwait(false) ?? []);
        // Between two holders the day's lookup still names one of them, usually the retired one. The recorded
        // dates say that nobody held the ticker, so that answer is not used. A sole claimant found outside its
        // own dates is a contradiction in the record instead.
        if (found is not null && claimants.Count < 2)
            return Refused(found.SecurityId, UnclaimedReason(symbol, found.SecurityId));

        if (owners.Count == 0 && await FindAssumedOwnerAsync(identities, symbol, through, ct).ConfigureAwait(false) is { } assumed)
            return await RecordedLaterAsync(assumed.Owner.SecurityId, assumed.RecordedFrom).ConfigureAwait(false);

        return claimants.Count == 0 ? new() : await UnknownOwnerAsync(claimants).ConfigureAwait(false);

        async Task<ReplaySecurityResolution> RecordedLaterAsync(Guid securityId, DateTimeOffset? tickerRecordedFrom)
        {
            if (requireRecordedByThen)
                return Refused(securityId, NotRecordedReason(symbol, securityId, appliedOn));
            var applied = await ReadAsync(identities, securityId, appliedOn, knownOn, ct, master).ConfigureAwait(false);
            return applied.Count == 0
                ? Refused(securityId, NoTermsReason(symbol, securityId, appliedOn))
                : new() { Security = applied[^1].Security, RecordedLater = applied, TickerRecordedFrom = tickerRecordedFrom };
        }

        // Shares are the only assumption a run may make, and only when no record contradicts it.
        async Task<ReplaySecurityResolution> UnknownOwnerAsync(IReadOnlyList<SecurityIdentityClaim> claims)
        {
            var recorded = claims is [var only]
                ? $"Ticker {symbol} is recorded for security {only.SecurityId}, but not"
                : $"Ticker {symbol} is recorded for {claims.Count} securities ({string.Join(", ", claims.Take(5).Select(static claim => claim.SecurityId))}{(claims.Count > 5 ? ", …" : "")}), but not for one of them alone";
            recorded += FormattableString.Invariant($" from {from.Instant:yyyy-MM-dd} to {through.Instant:yyyy-MM-dd}. ");
            foreach (var claim in claims)
            {
                var classes = await RecordedAssetClassesAsync(claim.SecurityId).ConfigureAwait(false);
                var what = classes.FirstOrDefault(static name => !BacktestInstrumentSupport.IsShareSized(name));
                if (classes.Count == 0 || what is not null)
                {
                    return Refused(claims.Count == 1 ? claim.SecurityId : null, recorded
                        + (what is null ? $"What {claim.SecurityId} is could not be read" : $"Security {claim.SecurityId} is a {what}")
                        + ", so the ticker is not assumed to be shares. Record who held it then with an approved historical identifier window, or replay a later period.");
                }
            }

            return new() { OwnerUnknown = recorded + "It is replayed as plain shares, without recorded terms or corporate actions." };
        }

        async Task<IReadOnlyList<string>> RecordedAssetClassesAsync(Guid securityId)
        {
            if ((identities as ISecurityAppliedTermsReader ?? master as ISecurityAppliedTermsReader) is { } reader)
                return [.. (await reader.GetAppliedTermsAsync(securityId, EveryPeriod, knownOn, ct).ConfigureAwait(false)).Select(static terms => terms.Security.AssetClass)];
            return master is not null && await master.GetByIdAsync(securityId, ct).ConfigureAwait(false) is { } current ? [current.AssetClass] : [];
        }

        static ReplaySecurityResolution Refused(Guid? securityId, string reason) => new() { Refusal = reason, RefusedSecurityId = securityId };
    }

    private static readonly AppliedOn EveryPeriod = new(DateTimeOffset.MaxValue);

    /// <summary>
    /// The known owner's terms on <paramref name="appliedOn"/>, oldest period first. When every recorded
    /// period starts later, the earliest recorded definition (<see cref="SecurityAppliedTermsBasis.EarliestRecorded"/>).
    /// Without a dated reader, today's definition is used only when it was already effective on that date.
    /// </summary>
    public static async Task<IReadOnlyList<SecurityAppliedTerms>> ReadAsync(
        ISecurityIdentityQueryService identities, Guid securityId, AppliedOn appliedOn, KnownOn knownOn,
        CancellationToken ct = default, ISecurityMasterQueryService? master = null)
    {
        ArgumentNullException.ThrowIfNull(identities);
        if ((identities as ISecurityAppliedTermsReader ?? master as ISecurityAppliedTermsReader) is { } reader)
        {
            var applied = await reader.GetAppliedTermsAsync(securityId, appliedOn, knownOn, ct).ConfigureAwait(false);
            if (applied.Count > 0)
                return applied;
            var later = await reader.GetAppliedTermsAsync(securityId, EveryPeriod, knownOn, ct).ConfigureAwait(false);
            // The first load can name the wrong class. A later correction of what the security is then says
            // more about the past than the load does, so a corrected bond is never replayed as shares.
            return later is [.., var latest]
                ? [later.First(terms => string.Equals(terms.Security.AssetClass, latest.Security.AssetClass, StringComparison.OrdinalIgnoreCase))
                    with { Basis = SecurityAppliedTermsBasis.EarliestRecorded }]
                : [];
        }

        master ??= identities as ISecurityMasterQueryService;
        var current = master is null ? null : await master.GetByIdAsync(securityId, ct).ConfigureAwait(false);
        return current is not null && current.SecurityId == securityId && current.EffectiveFrom <= appliedOn.Instant
            ? [new(current, null, current.EffectiveFrom, null, SecurityAppliedTermsBasis.CurrentDefinition)]
            : [];
    }

    /// <summary>Why a run is refused when the identifier lookup names a security the ticker's dates do not.</summary>
    private static string UnclaimedReason(string symbol, Guid securityId) =>
        $"ticker {symbol} resolved to {securityId} without a matching ownership claim in the replay window. Check identifier validity dates.";

    /// <summary>Why a run is refused when the owner is known and its terms cannot be read.</summary>
    private static string NoTermsReason(string symbol, Guid securityId, AppliedOn appliedOn) =>
        FormattableString.Invariant($"Ticker {symbol} belongs to security {securityId}, but no terms can be read for it on {appliedOn.Instant:yyyy-MM-dd}. ") +
        "How to size and price it is unknown, so it is not assumed to be shares.";

    /// <summary>Why a run that accepts only terms recorded in time is refused.</summary>
    private static string NotRecordedReason(string symbol, Guid securityId, AppliedOn appliedOn) =>
        FormattableString.Invariant($"Ticker {symbol} belongs to security {securityId}, whose terms were not recorded by {appliedOn.Instant:yyyy-MM-dd}. ") +
        "This run accepts only terms recorded by its last day. Turn that requirement off to use later-recorded terms.";
}
