using System.Text.Json.Serialization;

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
    CurrentDefinition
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
/// The one fallback for a replay that ends before its security was loaded. An as-of identifier lookup
/// then finds the owner but no recorded event, and returns null. Every replay path resolves that case
/// here, so the engine, its corporate actions and its preflight cannot disagree.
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
    /// The known owner's terms on <paramref name="appliedOn"/>, oldest period first. Without a dated
    /// reader, today's definition is used only when it was already effective on that date.
    /// </summary>
    public static async Task<IReadOnlyList<SecurityAppliedTerms>> ReadAsync(
        ISecurityIdentityQueryService identities, Guid securityId, AppliedOn appliedOn, KnownOn knownOn,
        CancellationToken ct = default, ISecurityMasterQueryService? master = null)
    {
        ArgumentNullException.ThrowIfNull(identities);
        if ((identities as ISecurityAppliedTermsReader ?? master as ISecurityAppliedTermsReader) is { } reader)
            return await reader.GetAppliedTermsAsync(securityId, appliedOn, knownOn, ct).ConfigureAwait(false);

        master ??= identities as ISecurityMasterQueryService;
        var current = master is null ? null : await master.GetByIdAsync(securityId, ct).ConfigureAwait(false);
        return current is not null && current.SecurityId == securityId && current.EffectiveFrom <= appliedOn.Instant
            ? [new(current, null, current.EffectiveFrom, null, SecurityAppliedTermsBasis.CurrentDefinition)]
            : [];
    }

    /// <summary>Why a run is refused when the owner is known and its terms are not.</summary>
    public static string NoTermsReason(string symbol, Guid securityId, AppliedOn appliedOn) =>
        $"Ticker {symbol} belongs to security {securityId}, but the Security Master has no terms for it on {appliedOn.Instant:yyyy-MM-dd}. " +
        "How to size and price it is unknown, so it is not assumed to be shares. Correct the security's effective date, or replay a later period.";

    /// <summary>Why a run that accepts only terms recorded in time is refused.</summary>
    public static string NotRecordedReason(string symbol, Guid securityId, AppliedOn appliedOn) =>
        $"Ticker {symbol} belongs to security {securityId}, whose terms were not recorded by {appliedOn.Instant:yyyy-MM-dd}. " +
        "This run accepts only terms recorded by its last day. Turn that requirement off to use the terms that applied then as known now.";
}
