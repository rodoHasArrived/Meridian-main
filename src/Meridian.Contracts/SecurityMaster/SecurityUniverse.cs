using System.Text.Json.Serialization;

namespace Meridian.Contracts.SecurityMaster;

/// <summary>Why a recorded security is not in a universe.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SecurityUniverseExclusionReason>))]
public enum SecurityUniverseExclusionReason
{
    /// <summary>Its effective date is after the requested date.</summary>
    NotYetActive,

    /// <summary>It ended on or before the requested date.</summary>
    AlreadyEnded,

    /// <summary>It is recorded as not active, without an end date, so when it ended is unknown.</summary>
    EndDateUnknown,

    /// <summary>It was active, in another asset class than the one asked for.</summary>
    OtherAssetClass
}

/// <summary>
/// A page of the securities that existed on one date as known on another. Pages of one universe must
/// repeat the same <paramref name="KnownOn"/>, or a later recording could change membership between them.
/// </summary>
public sealed record SecurityUniverseRequest(
    AppliedOn ActiveOn, KnownOn KnownOn, string? AssetClass = null, Guid? After = null, int Take = SecurityUniverseRequest.DefaultTake)
{
    public const int DefaultTake = 100;
    public const int MaxTake = 500;
}

/// <summary>
/// One member. Name, class and currency are the latest recorded by the known-on instant; identifiers
/// are those valid on the requested date. <see cref="ActiveTo"/> is exclusive.
/// </summary>
public sealed record SecurityUniverseMember(
    Guid SecurityId, string DisplayName, string AssetClass, string Currency,
    DateTimeOffset ActiveFrom, DateTimeOffset? ActiveTo,
    IReadOnlyList<SecurityIdentifierDto> Identifiers, long StreamVersion);

public sealed record SecurityUniverseExclusion(SecurityUniverseExclusionReason Reason, int Securities);

/// <summary>Counts cover the whole universe on every page. <see cref="NextAfter"/> is null on the last one.</summary>
public sealed record SecurityUniversePage(
    DateTimeOffset ActiveOnUtc, DateTimeOffset KnownOnUtc, string? AssetClass,
    int TotalActive, IReadOnlyList<SecurityUniverseMember> Members, Guid? NextAfter,
    IReadOnlyList<SecurityUniverseExclusion> Excluded, IReadOnlyList<string> Limitations);

/// <summary>Lists the securities that existed then. Read-only.</summary>
public interface ISecurityUniverseReader
{
    /// <exception cref="ArgumentException">The page size, asset class or known-on instant is not usable.</exception>
    /// <exception cref="NotSupportedException">The store cannot read recorded states from one snapshot.</exception>
    Task<SecurityUniversePage> ReadUniverseAsync(SecurityUniverseRequest request, CancellationToken ct = default);
}
