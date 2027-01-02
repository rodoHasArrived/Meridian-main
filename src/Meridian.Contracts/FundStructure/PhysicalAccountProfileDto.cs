using Meridian.Contracts.Banking;
using Meridian.Contracts.Workstation;

namespace Meridian.Contracts.FundStructure;

/// <summary>
/// One financial account, as recorded at review time. The registry, balance, sync and broker
/// observations have independent dates. None of these observations authorize trading or payment.
/// Only publish the fields below, never a raw account, provider response or evidence path.
/// </summary>
public sealed record PhysicalAccountProfileDto(
    string FundProfileId, Guid FundId, Guid AccountId, string AccountCode, string DisplayName,
    AccountTypeDto AccountType, AccountOperationalStatusDto OperationalStatus, bool IsActive,
    DateTimeOffset EffectiveFrom, DateTimeOffset? EffectiveTo, string BaseCurrency, string? Institution,
    Guid? EntityId, Guid? VehicleId, Guid? SleeveId, string? PortfolioId, string? LedgerReference,
    string? StrategyId, string? RunId, string? MaskedBankAccount, string? MaskedCustodyAccount,
    DateTimeOffset ReviewedAt, ProfileBalanceDto? Balance, ProfileReadinessDto? Readiness,
    int? OpenBreaks, ProfileSyncDto? LatestSync, ProfileMarginDto? Margin,
    ProfileBrokerDto? Broker, ProfileBankLinkDto? BankLink, IReadOnlyList<string> Notices);

/// <summary>Amounts are invariant decimal strings in the currency of this observation.</summary>
public sealed record ProfileBalanceDto(TreasuryCashRead Read, string? SecuritiesMarketValue,
    string? AccruedInterest, string Freshness);

public sealed record ProfileReadinessDto(DateTimeOffset EvaluatedAt, bool IsReady,
    DateTimeOffset? LastSuccessfulSyncAt, IReadOnlyList<ProfileIssueDto> Issues);

public sealed record ProfileIssueDto(string Code, AccountReadinessSeverityDto Severity, string Title);

public sealed record ProfileSyncDto(Guid SyncHistoryId, AccountSyncStatusDto Status,
    AccountProviderLinkStatusDto ProviderLinkStatus, DateTimeOffset AttemptedAt,
    DateTimeOffset? CompletedAt, DateTimeOffset? FreshUntil);

/// <summary>Separate from the broker link. A historic margin snapshot may predate a relink.</summary>
public sealed record ProfileMarginDto(Guid MarginSnapshotId, DateTimeOffset EffectiveAt,
    DateTimeOffset RecordedAt, DateTimeOffset? FreshUntil, string Currency,
    MarginModelTypeDto MarginType, MarginCallStatusDto MarginCallStatus,
    string? InitialMargin, string? MaintenanceMargin, string? ExcessLiquidity,
    string? BuyingPower, string? LoanBalance, string? CollateralValue);

public sealed record ProfileBrokerDto(Guid LinkId, string ProviderId, string? Environment,
    DateTimeOffset LinkedAt, BrokerageAccountKindDto AccountKind, ProfileBrokerReportDto? Report,
    bool? BalanceMatchesLink);

/// <summary>A null flag means the broker did not report the permission.</summary>
public sealed record ProfileBrokerReportDto(DateTimeOffset ReportedAt, DateTimeOffset SyncedAt,
    BrokerObservationFreshnessDto Freshness, bool IsComplete, string? MarginRegime,
    bool? TradingBlocked, bool? TransfersBlocked, bool? AccountBlocked, bool? ShortingEnabled,
    int? OptionsApprovedLevel, int? OptionsTradingLevel, int? RestrictionCount,
    string? Currency, string? SettledCash, string? UnsettledCash, string? BuyingPower,
    string? MarginDebit, string? InitialMargin, string? MaintenanceMargin, string? ExcessLiquidity);

public sealed record ProfileBankLinkDto(string Environment, string Status, DateTimeOffset LinkedAt,
    bool? BalanceMatchesLink);
