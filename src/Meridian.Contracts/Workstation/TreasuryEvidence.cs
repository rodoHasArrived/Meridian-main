namespace Meridian.Contracts.Workstation;

/// <summary>Latest active-account evidence, independent of any published report period.</summary>
/// <param name="Notes">Which accounts the totals leave out, and why. Empty when they add every account.</param>
public sealed record TreasuryEvidenceDto(
    string FundProfileId,
    IReadOnlyList<TreasuryCurrencyEvidenceDto> Currencies,
    IReadOnlyList<string>? Notes = null);

/// <summary>Amounts are invariant decimal text to preserve source precision in browser clients.</summary>
public sealed record TreasuryCurrencyEvidenceDto(
    string Currency,
    string? Cash,
    string? PendingSettlement,
    int CashCount,
    int SettlementCount,
    DateOnly? OldestObservationDate,
    DateOnly? LatestObservationDate,
    DateOnly? OldestSettlementDate,
    DateOnly? LatestSettlementDate,
    IReadOnlyList<TreasuryAccountEvidenceDto> Accounts);

/// <summary>One latest observation or an explicit absence. No external identifiers or bank details.</summary>
/// <param name="LeftOutReason">Why the currency totals do not add this account, or null when they do.</param>
public sealed record TreasuryAccountEvidenceDto(
    string AccountCode,
    string Structure,
    string? Cash,
    string? PendingSettlement,
    DateOnly? AsOfDate,
    Guid? SnapshotId,
    DateTimeOffset? RecordedAt,
    string? Source,
    string? LeftOutReason = null);
