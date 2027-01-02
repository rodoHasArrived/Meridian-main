using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Contracts;

/// <summary>
/// Single-family-office overview payload for browser and desktop operator workstations.
/// </summary>
public sealed record FamilyOfficeOverviewDto(
    string FamilyOfficeId,
    string DisplayName,
    string BaseCurrency,
    DateOnly AsOfDate,
    FamilyBalanceSheetDto BalanceSheet,
    IReadOnlyList<FamilyEntityDto> Entities,
    FamilyOwnershipGraphDto OwnershipGraph,
    IReadOnlyList<FamilyAccountSummaryDto> Accounts,
    IReadOnlyList<FamilyAssetSummaryDto> PublicAssets,
    IReadOnlyList<PrivateAssetSummaryDto> PrivateAssets,
    IReadOnlyList<CapitalCommitmentDto> CapitalCommitments,
    IReadOnlyList<CapitalActivityDto> RecentCapitalActivity,
    FamilyOfficeReadinessDto Readiness,
    IReadOnlyList<FamilyOfficeEvidenceLinkDto> EvidenceLinks,
    IReadOnlyList<FamilyOfficeClientOptionDto>? AvailableClients = null,
    IReadOnlyList<FamilyAccountCoverageDto>? AccountCoverage = null);

/// <summary>
/// Whether one visible account counts in the household totals, and why. Every account linked to the
/// selected client has exactly one row; an account linked to no client is listed as unassigned.
/// <paramref name="State"/> is one of <see cref="FamilyAccountCoverageStates"/>.
/// <paramref name="AsOfDate"/> is <see langword="null"/> when no balance is retained.
/// <paramref name="StatementCheckStatus"/> is the outcome of the last recorded statement check for
/// <paramref name="StatementCheckDate"/>; both are <see langword="null"/> when none was recorded.
/// </summary>
public sealed record FamilyAccountCoverageDto(
    string AccountId,
    string DisplayName,
    string? OwnerEntityId,
    string? OwnerName,
    string? Custodian,
    string? Currency,
    string State,
    bool IsInTotal,
    bool IsStale,
    string? SourceSystem,
    DateOnly? AsOfDate,
    string ReconciliationStatus,
    string? Reason,
    string? NextAction,
    DateOnly? StatementCheckDate = null,
    string? StatementCheckStatus = null);

/// <summary>Coverage states for <see cref="FamilyAccountCoverageDto"/>.</summary>
public static class FamilyAccountCoverageStates
{
    public const string Included = "Included";
    public const string Stale = "Stale";
    public const string CashOnly = "CashOnly";
    public const string Missing = "Missing";
    public const string ComparisonOnly = "ComparisonOnly";
    public const string OtherCurrency = "OtherCurrency";
    public const string CurrencyUnknown = "CurrencyUnknown";
    public const string DuplicateLink = "DuplicateLink";
    public const string Unassigned = "Unassigned";

    /// <summary>A paper account or simulated run. Its money is not real, so it is never in the total.</summary>
    public const string Paper = "Paper";
}

/// <summary>
/// Investment returns for the accounts counted in the household total: the total first, then each owner,
/// then each account. <paramref name="Notes"/> says which accounts are outside the measurement.
/// </summary>
public sealed record FamilyReturnsDto(
    string FamilyOfficeId,
    string DisplayName,
    string BaseCurrency,
    IReadOnlyList<FamilyReturnScopeDto> Scopes,
    IReadOnlyList<string> Notes,
    DateTimeOffset GeneratedAtUtc);

/// <summary>
/// The return of one group of accounts over the longest period that all of them support.
/// <paramref name="Figures"/> is empty when no period can be measured, and
/// <paramref name="MissingHistory"/> then names the accounts and dates that prevent it.
/// </summary>
/// <param name="ScopeKind"><c>Total</c>, <c>Entity</c> or <c>Account</c>.</param>
/// <param name="NetPaidIn">Money paid in less money taken out, without transfers inside the group.</param>
public sealed record FamilyReturnScopeDto(
    string ScopeKind,
    string ScopeId,
    string DisplayName,
    int AccountCount,
    string Currency,
    DateOnly? PeriodStart,
    DateOnly? PeriodEnd,
    decimal? OpeningValue,
    decimal? ClosingValue,
    decimal? NetPaidIn,
    IReadOnlyList<PerformanceReturnFigureDto> Figures,
    IReadOnlyList<string> MissingHistory,
    IReadOnlyList<string> Notes)
{
    public IReadOnlyList<FamilyTransferReviewDto> TransferReview { get; init; } = [];
}

/// <summary>Measured rows only. Never expose retained counterparty or journal identities.</summary>
public sealed record FamilyTransferReviewDto(string Reason, int Count, DateOnly FirstDate, DateOnly LastDate);

public sealed record FamilyOfficeClientOptionDto(string ClientId, string DisplayName);

/// <summary>
/// Common endpoint state for family-office workstation reads, including empty and degraded guidance.
/// </summary>
public sealed record FamilyOfficeEndpointStateDto(
    bool IsEmpty,
    string? EmptyStateGuidance,
    IReadOnlyList<string> Warnings,
    DateTimeOffset GeneratedAtUtc);

public sealed record FamilyOfficeBalanceSheetResponseDto(
    FamilyBalanceSheetDto BalanceSheet,
    FamilyOfficeEndpointStateDto State);

public sealed record FamilyOfficeEntitiesResponseDto(
    IReadOnlyList<FamilyEntityDto> Entities,
    FamilyOfficeEndpointStateDto State);

public sealed record FamilyOfficeOwnershipGraphResponseDto(
    FamilyOwnershipGraphDto OwnershipGraph,
    FamilyOfficeEndpointStateDto State);

/// <summary>
/// Consolidated family balance sheet with evidence fields retained for operator review.
/// Every total is in <paramref name="BaseCurrency"/>. Account balances held in another currency are
/// not converted; they are listed in <paramref name="OtherCurrencyBalances"/> and left out of the totals.
/// </summary>
public sealed record FamilyBalanceSheetDto(
    string FamilyOfficeId,
    string BaseCurrency,
    decimal TotalAssets,
    decimal TotalLiabilities,
    decimal NetWorth,
    decimal LiquidAssets,
    decimal MarketableSecurities,
    decimal PrivateAssets,
    decimal RealAssets,
    decimal CashAndEquivalents,
    decimal UnfundedCommitments,
    string SourceSystem,
    string? SourceDocumentId,
    DateOnly AsOfDate,
    DateOnly? ValuationDate,
    string EvidenceCompleteness,
    string ReconciliationStatus,
    string? LastReviewedBy,
    DateTimeOffset? LastReviewedAtUtc,
    IReadOnlyList<FamilyCurrencyBalanceDto>? OtherCurrencyBalances = null);

/// <summary>
/// Household balances held in one currency other than the family's base currency, in that currency.
/// </summary>
public sealed record FamilyCurrencyBalanceDto(
    string Currency,
    int AccountCount,
    decimal CashAndEquivalents,
    decimal MarketableSecurities,
    decimal AccruedIncome,
    decimal Liabilities);

/// <summary>
/// Legal, trust, fund, household, or operating entity in the family office structure.
/// </summary>
public sealed record FamilyEntityDto(
    string EntityId,
    string DisplayName,
    string EntityType,
    string? Jurisdiction,
    string? TaxResidency,
    string BaseCurrency,
    string? ParentEntityId,
    decimal? OwnershipPercent,
    bool IsOperatingEntity,
    IReadOnlyList<FamilyOfficeEvidenceLinkDto> EvidenceLinks);

/// <summary>
/// Ownership graph used by operator surfaces to explain control, trust, and entity relationships.
/// </summary>
public sealed record FamilyOwnershipGraphDto(
    DateOnly AsOfDate,
    IReadOnlyList<FamilyOwnershipNodeDto> Nodes,
    IReadOnlyList<FamilyOwnershipEdgeDto> Edges,
    IReadOnlyList<FamilyOfficeEvidenceLinkDto> EvidenceLinks);

public sealed record FamilyOwnershipNodeDto(
    string NodeId,
    string DisplayName,
    string NodeType,
    string? EntityId,
    string? Jurisdiction,
    string? Currency);

public sealed record FamilyOwnershipEdgeDto(
    string EdgeId,
    string SourceNodeId,
    string TargetNodeId,
    string RelationshipType,
    decimal? OwnershipPercent,
    DateOnly? EffectiveFrom,
    DateOnly? EffectiveTo,
    string? SourceDocumentId,
    string? Notes = null);

public sealed record FamilyAccountSummaryDto(
    string AccountId,
    string EntityId,
    string DisplayName,
    string AccountType,
    string? Custodian,
    string? ProviderAccountId,
    string Currency,
    decimal CashBalance,
    decimal MarketValue,
    decimal AccruedIncome,
    decimal TotalEquity,
    string SourceSystem,
    string? SourceDocumentId,
    DateOnly AsOfDate,
    DateOnly? ValuationDate,
    string EvidenceCompleteness,
    string ReconciliationStatus,
    string? LastReviewedBy,
    DateTimeOffset? LastReviewedAtUtc);

/// <summary>
/// One household security holding. Cost and gain are <see langword="null"/> when the source retained
/// neither, and the net-worth share is <see langword="null"/> when the holding is not in the family's
/// base currency or the base-currency total is not positive. Unknown is not zero.
/// </summary>
public sealed record FamilyAssetSummaryDto(
    string AssetId,
    string EntityId,
    string? AccountId,
    string DisplayName,
    string AssetClass,
    string? Symbol,
    string Currency,
    decimal Quantity,
    decimal? MarketValue,
    decimal? CostBasis,
    decimal? UnrealizedGainLoss,
    decimal? PercentOfNetWorth,
    string SourceSystem,
    string? SourceDocumentId,
    DateOnly AsOfDate,
    DateOnly? ValuationDate,
    string EvidenceCompleteness,
    string ReconciliationStatus,
    string? LastReviewedBy,
    DateTimeOffset? LastReviewedAtUtc,
    /// <summary>Interest earned but not yet paid. It is part of net worth and not of the market value.</summary>
    decimal? AccruedInterest = null);

/// <summary>
/// Summary for assets that require valuation evidence instead of exchange-traded marks.
/// </summary>
/// <summary>
/// An asset no institution reports on. <paramref name="CurrentValue"/> is only a value when
/// <paramref name="ValuationState"/> is Current or Stale; otherwise it is unknown, not zero.
/// </summary>
public sealed record PrivateAssetSummaryDto(
    string PrivateAssetId,
    string EntityId,
    string DisplayName,
    string AssetType,
    string Currency,
    decimal CurrentValue,
    decimal? CommitmentAmount,
    decimal? CalledCapital,
    decimal? DistributedCapital,
    string? ValuationMethod,
    string SourceSystem,
    string? SourceDocumentId,
    DateOnly AsOfDate,
    DateOnly? ValuationDate,
    string EvidenceCompleteness,
    string ReconciliationStatus,
    string? LastReviewedBy,
    DateTimeOffset? LastReviewedAtUtc,
    string? ValuationState = null,
    bool IsInTotal = false,
    int? ValuationAgeDays = null);

public sealed record CapitalCommitmentDto(
    string CommitmentId,
    string EntityId,
    string VehicleName,
    string Strategy,
    string Currency,
    [property: System.Text.Json.Serialization.JsonRequired] decimal CommitmentAmount,
    [property: System.Text.Json.Serialization.JsonRequired] decimal CalledAmount,
    [property: System.Text.Json.Serialization.JsonRequired] decimal UnfundedAmount,
    [property: System.Text.Json.Serialization.JsonRequired] decimal DistributedAmount,
    [property: System.Text.Json.Serialization.JsonRequired] decimal CurrentNav,
    int? VintageYear,
    string SourceSystem,
    string? SourceDocumentId,
    DateOnly AsOfDate,
    DateOnly? ValuationDate,
    string EvidenceCompleteness,
    string ReconciliationStatus,
    string? LastReviewedBy,
    DateTimeOffset? LastReviewedAtUtc,
    bool BalancesAvailable = true,
    string BalanceStatus = "Retained",
    string? SnapshotId = null,
    int? SourceRevision = null,
    DateTimeOffset? RecordedAtUtc = null,
    PrivateCapitalExactBalancesDto? ExactBalances = null,
    string? SourceContentSha256 = null);

public sealed record PrivateCapitalExactBalancesDto(string CommitmentAmount, string CalledAmount,
    string UnfundedAmount, string DistributedAmount, string CurrentNav);

/// <summary>Retained source revisions, never inferred from ownership assignments or posting intent.</summary>
public sealed record PrivateCapitalLifecycleDocumentDto(
    int SchemaVersion,
    IReadOnlyList<PrivateCapitalSnapshotDto> Snapshots,
    IReadOnlyList<PrivateCapitalActivitySourceDto> Activities);

public sealed record PrivateCapitalSnapshotDto(
    string FamilyOfficeId,
    string SnapshotId,
    int Revision,
    DateTimeOffset RecordedAtUtc,
    CapitalCommitmentDto Commitment);

public sealed record PrivateCapitalActivitySourceDto(
    string FamilyOfficeId,
    DateTimeOffset RecordedAtUtc,
    CapitalActivityDto Activity);

public sealed record CapitalActivityDto(
    string ActivityId,
    string CommitmentId,
    string EntityId,
    string ActivityType,
    string Currency,
    [property: System.Text.Json.Serialization.JsonRequired] decimal Amount,
    DateOnly EffectiveDate,
    DateOnly? NoticeDate,
    DateOnly? DueDate,
    string Status,
    string SourceSystem,
    string? SourceDocumentId,
    DateOnly AsOfDate,
    DateOnly? ValuationDate,
    string EvidenceCompleteness,
    string ReconciliationStatus,
    string? LastReviewedBy,
    DateTimeOffset? LastReviewedAtUtc);

/// <summary>
/// Operator readiness projection for whether the family-office workspace can be trusted for decisions.
/// </summary>
public sealed record FamilyOfficeReadinessDto(
    string Status,
    string EvidenceCompleteness,
    string ReconciliationStatus,
    int OpenExceptionCount,
    int ItemsNeedingReviewCount,
    DateTimeOffset GeneratedAtUtc,
    string? LastReviewedBy,
    DateTimeOffset? LastReviewedAtUtc,
    IReadOnlyList<string> Blockers,
    IReadOnlyList<FamilyOfficeEvidenceLinkDto> EvidenceLinks);

/// <summary>
/// Link to a source document, packet, or operator evidence route backing a family-office value.
/// </summary>
public sealed record FamilyOfficeEvidenceLinkDto(
    string EvidenceId,
    string SourceSystem,
    string? SourceDocumentId,
    string Label,
    string EvidenceType,
    string? Route,
    DateTimeOffset? CapturedAtUtc,
    DateOnly? AsOfDate,
    DateOnly? ValuationDate,
    string? CompletenessStatus);
