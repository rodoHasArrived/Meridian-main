namespace Meridian.Contracts.Workstation;

/// <summary>Latest active-account evidence, independent of any published report period.</summary>
public sealed record TreasuryEvidenceDto(
    string FundProfileId,
    IReadOnlyList<TreasuryCurrencyEvidenceDto> Currencies);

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
public sealed record TreasuryAccountEvidenceDto(
    string AccountCode,
    string Structure,
    string? Cash,
    string? PendingSettlement,
    DateOnly? AsOfDate,
    Guid? SnapshotId,
    DateTimeOffset? RecordedAt,
    string? Source);
