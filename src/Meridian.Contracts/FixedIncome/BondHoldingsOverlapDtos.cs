namespace Meridian.Contracts.FixedIncome;

/// <summary>
/// Relates screened bonds to one account's accepted holdings. <see cref="IssuerLimit"/> is an
/// optional fraction of the account's bond face in the candidate's currency (0.1 is 10%).
/// </summary>
public sealed record BondHoldingsOverlapRequest(DateOnly AsOf, DateTimeOffset KnownAtUtc,
    IReadOnlyList<Guid> SecurityIds, decimal? IssuerLimit = null);

/// <summary>Face the account holds in one bond. Short positions are negative.</summary>
public sealed record BondHeldPosition(Guid SecurityId, string DisplayName, string Currency, decimal CurrentFace);

/// <summary>
/// One candidate against the account. <see cref="IssuerShare"/> is the issuer's gross current face
/// over the account's gross bond face in <see cref="Currency"/>, before any purchase; it is null
/// with a reason when either side cannot be established.
/// </summary>
public sealed record BondHoldingsOverlapRow(Guid SecurityId, string Currency, string? IssuerName,
    BondHeldPosition? Held, IReadOnlyList<BondHeldPosition> SameIssuer, decimal? IssuerShare,
    string? IssuerShareReason, bool ReachesIssuerLimit);

/// <summary>
/// Informational. Null <see cref="HoldingsAsOf"/> means no accepted snapshot exists by the cutoffs,
/// which is not the same as holding nothing.
/// </summary>
public sealed record BondHoldingsOverlapResult(Guid AccountId, DateOnly? HoldingsAsOf, Guid? HoldingsBatchId,
    string? HoldingsContentHash, IReadOnlyList<BondHoldingsOverlapRow> Rows, IReadOnlyList<string> Notes);

public interface IBondHoldingsOverlapService
{
    Task<BondHoldingsOverlapResult> CompareAsync(Guid accountId, BondHoldingsOverlapRequest request, CancellationToken ct = default);
}
