using System.Globalization;
using System.Text.Json.Serialization;
using Meridian.Contracts.Operations;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.Workstation;

[JsonConverter(typeof(JsonStringEnumConverter<WorkstationBrokerageSyncHealth>))]
public enum WorkstationBrokerageSyncHealth
{
    Unlinked = 0,
    Healthy = 1,
    Stale = 2,
    Degraded = 3,
    Failed = 4
}

[JsonConverter(typeof(JsonStringEnumConverter<BrokerageAccountKindDto>))]
public enum BrokerageAccountKindDto
{
    Unknown = 0,
    TaxableBrokerage = 1,
    RothIra = 2,
    TraditionalIra = 3
}

[JsonConverter(typeof(JsonStringEnumConverter<BrokerageConnectionStateDto>))]
public enum BrokerageConnectionStateDto
{
    NotConfigured = 0,
    Disconnected = 1,
    AuthorizationPending = 2,
    Connected = 3,
    ReauthorizationRequired = 4,
    Degraded = 5
}

public sealed record WorkstationBrokerageSyncRunRequestDto(
    string? ProviderId = null,
    string? ExternalAccountId = null,
    string? RequestedBy = null,
    DateTimeOffset? Since = null,
    BrokerageAccountKindDto AccountKind = BrokerageAccountKindDto.Unknown)
{
    public string? ConnectionId { get; init; }
    public string? Environment { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<BrokerageDiscoveryStatusDto>))]
public enum BrokerageDiscoveryStatusDto
{
    Unavailable = 0,
    Success,
    NoVisibleAccounts,
    Partial,
    NotRegistered,
    InvalidResponse
}

/// <summary>
/// One scoped catalog read. The count includes only accounts the caller may see. Support means
/// an adapter is registered, and establishes neither account entitlement nor transaction authority.
/// A provider has one outcome per connection read, so a provider id can appear more than once.
/// </summary>
public sealed record BrokerageCatalogOutcomeDto(
    string ProviderId,
    BrokerageDiscoveryStatusDto Status,
    int AccountCount,
    bool PortfolioSupported,
    bool ActivitySupported)
{
    /// <summary>The connection whose login was read. Null when the read is not tied to a connection.</summary>
    public string? ConnectionId { get; init; }
}

/// <summary>
/// Discovery covers authorized links only. Completeness says whether each of those links could be
/// matched to a catalog entry. It does not attest to the freshness or completeness of a portfolio.
/// </summary>
public sealed record BrokerageAccountDiscoveryDto(
    IReadOnlyList<WorkstationBrokerageAccountDto> Accounts,
    IReadOnlyList<BrokerageCatalogOutcomeDto> Providers,
    int UnverifiedLinks,
    bool IsComplete);

public sealed record WorkstationBrokerageAccountDto(
    string ProviderId,
    string AccountId,
    string DisplayName,
    string Status,
    string Currency,
    DateTimeOffset RetrievedAt,
    BrokerageAccountKindDto AccountKind = BrokerageAccountKindDto.Unknown)
{
    /// <summary>The connection whose login listed the account; name it when linking. Null when the read is not tied to a connection.</summary>
    public string? ConnectionId { get; init; }

    /// <summary>
    /// The name the connection holds for this account; link with it. A broker can name one
    /// account twice, as Alpaca does by number and UUID, and a sync accepts only the name the connection
    /// holds. Null when the read is not tied to a named account.
    /// </summary>
    public string? ConfiguredAccountId { get; init; }

    /// <summary>
    /// Every name the broker gave for this account, when it gave more than one. An existing link under
    /// any of them is a link to this account. Null when <see cref="AccountId"/> is the only name.
    /// </summary>
    public IReadOnlyList<string>? AccountIds { get; init; }

    /// <summary>The environment the login reads, such as <c>paper</c> or <c>live</c>. Null when the read does not say.</summary>
    public string? Environment { get; init; }
}

public sealed record WorkstationBrokerageAccountLinkDto(
    Guid FundAccountId,
    string ProviderId,
    string ExternalAccountId,
    string DisplayName,
    DateTimeOffset LinkedAt,
    string? LinkedBy = null,
    BrokerageAccountKindDto AccountKind = BrokerageAccountKindDto.Unknown,
    string? ConnectionId = null)
{
    /// <summary>The immutable history record established by an explicit link. Absent on legacy and inferred links.</summary>
    public Guid? LinkId { get; init; }
    public string? Environment { get; init; }

    /// <summary>Server-derived owner of an explicit, comparison-only account link.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AmountPassportScopeDto? ComparisonScope { get; init; }
}

public sealed record BrokerageAccountLinkRequestDto(
    string ProviderId,
    string ExternalAccountId,
    string? DisplayName = null,
    string? LinkedBy = null,
    BrokerageAccountKindDto AccountKind = BrokerageAccountKindDto.Unknown,
    string? ConnectionId = null)
{
    public string? Environment { get; init; }
}

/// <summary>
/// One immutable, effective-dated link between a fund account and a brokerage account. A relink
/// appends a new record that supersedes the previous one; records are never rewritten.
/// </summary>
public sealed record BrokerageAccountLinkRecordDto(
    Guid LinkId,
    int SchemaVersion,
    Guid FundAccountId,
    string ProviderId,
    string ExternalAccountId,
    string? ConnectionId,
    string DisplayName,
    BrokerageAccountKindDto AccountKind,
    DateTimeOffset EffectiveFrom,
    string? LinkedBy,
    Guid? SupersedesLinkId)
{
    public const int CurrentSchemaVersion = 1;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Environment { get; init; }

    /// <summary>Server-derived owner of an explicit, comparison-only account link.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AmountPassportScopeDto? ComparisonScope { get; init; }
}

/// <summary>A link record with the end of its effective period; <c>EffectiveTo</c> is null for the current link.</summary>
public sealed record BrokerageAccountLinkPeriodDto(
    BrokerageAccountLinkRecordDto Record,
    DateTimeOffset? EffectiveTo,
    bool IsCurrent);

/// <summary>The append-only link history for one fund account, oldest first.</summary>
public sealed record BrokerageAccountLinkHistoryDto(
    Guid FundAccountId,
    IReadOnlyList<BrokerageAccountLinkPeriodDto> Links);

public sealed record WorkstationBrokerageSyncStatusDto(
    Guid FundAccountId,
    string? ProviderId,
    string? ExternalAccountId,
    WorkstationBrokerageSyncHealth Health,
    bool IsLinked,
    bool IsStale,
    DateTimeOffset? LastAttemptedSyncAt,
    DateTimeOffset? LastSuccessfulSyncAt,
    string? LastError,
    int PositionCount,
    int OpenOrderCount,
    int FillCount,
    int CashTransactionCount,
    int SecurityMissingCount,
    IReadOnlyList<string> Warnings,
    BrokerageAccountKindDto AccountKind = BrokerageAccountKindDto.Unknown)
{
    public Guid? LinkId { get; init; }
    /// <summary>Receipt is per attempt, independent of previously retained evidence and completeness.</summary>
    public bool? PortfolioReceived { get; init; }
    /// <summary>When present, the observation is for comparison only. It stays out of accounting capture, and out of totals until someone accepts it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ComparisonAsOf { get; init; }
    public bool? ActivityReceived { get; init; }
    public bool? PortfolioComplete { get; init; }
    public bool? ActivityComplete { get; init; }
    public bool? CashTransactionsSupported { get; init; }
    public string? Environment { get; init; }
}

public sealed record BrokerageConnectionStatusDto(
    string ProviderId,
    string DisplayName,
    BrokerageConnectionStateDto State,
    bool IsConfigured,
    bool IsConnected,
    string? AuthorizationUrl,
    DateTimeOffset? ConnectedAt,
    DateTimeOffset? ExpiresAt,
    string? LastError,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Scopes,
    string? Environment = null,
    string? ExternalAccountId = null,
    DateTimeOffset? VerifiedAt = null,
    string? MaskedKeyId = null);

public sealed record AlpacaBrokerageConnectionRequestDto(
    string? KeyId,
    string? SecretKey,
    string? Environment = "paper");

/// <summary>Half-open UTC bounds of a broker activity read or a gap between reads.</summary>
public sealed record BrokerageActivityIntervalDto(DateTimeOffset FromInclusive, DateTimeOffset UntilExclusive);

/// <summary>Read coverage as of synchronization. A covered window does not establish settlement or finality.</summary>
public sealed record BrokerageActivityCoverageReportDto(
    string Status,
    DateTimeOffset? FromInclusive,
    DateTimeOffset? UntilExclusive,
    IReadOnlyList<BrokerageActivityIntervalDto> CoveredIntervals,
    IReadOnlyList<BrokerageActivityIntervalDto> MissingIntervals);

public sealed record BrokeragePortfolioPerformancePointDto(
    DateOnly Date,
    decimal Equity,
    decimal Cash,
    decimal NetCashFlow,
    string? Currency = null);

public sealed record BrokeragePortfolioPerformanceDto(
    Guid FundAccountId,
    string? ProviderId,
    string? ExternalAccountId,
    BrokerageAccountKindDto AccountKind,
    DateOnly? From,
    DateOnly? To,
    bool HasSufficientHistory,
    decimal? BeginningEquity,
    decimal? EndingEquity,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] decimal? NetCashFlow,
    decimal? CashAdjustedReturn,
    decimal? CashAdjustedReturnPercent,
    IReadOnlyList<BrokeragePortfolioPerformancePointDto> Points,
    IReadOnlyList<string> Warnings,
    // W10-PERF-001 extends this seam rather than adding a parallel performance API.
    // CashAdjustedReturn above keeps its original arithmetic (every cash transaction treated as
    // a flow); these figures treat only deposits, withdrawals, and transfers as external flows.
    IReadOnlyList<PerformanceReturnFigureDto>? ReturnFigures = null,
    string? Currency = null,
    DateTimeOffset? SyncedAt = null)
{
    public BrokerageActivityCoverageReportDto? Coverage { get; init; }
    public Guid? LinkId { get; init; }
    // Existing clients keep numeric fields. Browser clients can avoid a round trip through doubles.
    public string? NetCashFlowExact => NetCashFlow?.ToString(CultureInfo.InvariantCulture);
    public string? BeginningEquityExact => BeginningEquity?.ToString(CultureInfo.InvariantCulture);
    public string? EndingEquityExact => EndingEquity?.ToString(CultureInfo.InvariantCulture);
    public string? CashAdjustedReturnExact => CashAdjustedReturn?.ToString(CultureInfo.InvariantCulture);
}

public sealed record BrokerageCashFlowEntryDto(
    string TransactionId,
    string TransactionType,
    string Category,
    decimal Amount,
    string Currency,
    DateTimeOffset PostedAt,
    string? Symbol = null,
    string? Description = null)
{
    /// <summary>Local reader evidence. Only an untyped legacy row can fall back from Other to a raw provider code.</summary>
    [JsonIgnore]
    public bool CategoryInferredFromText { get; init; }

    /// <summary>Typed financing charge retained for comparison with statement activity.</summary>
    [JsonIgnore]
    public bool IsFinancingCharge { get; init; }
}

/// <summary>
/// Observed cash in a single native currency. Outflows are positive magnitudes. The three signed
/// components sum to net cash flow and use the brokerage return kernel's capital classification.
/// Amounts cross the new JSON boundary as exact decimal strings.
/// </summary>
[JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
public sealed record BrokerageCashFlowCurrencyTotalDto(
    string Currency,
    decimal TotalInflows,
    decimal TotalOutflows,
    decimal NetCashFlow,
    [property: JsonNumberHandling(JsonNumberHandling.Strict)] int TransactionCount,
    decimal ExternalCapital,
    decimal OtherActivity,
    decimal Unclassified);

/// <summary>
/// Retained transactions posted in the requested UTC date range. The legacy scalar totals are
/// available only for a single known currency without a known activity gap. Currency totals cover
/// the identified observations only. Entries with unknown currency remain available for review.
/// </summary>
public sealed record BrokerageCashFlowSummaryDto(
    Guid FundAccountId,
    string? ProviderId,
    string? ExternalAccountId,
    BrokerageAccountKindDto AccountKind,
    DateOnly? From,
    DateOnly? To,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] decimal? TotalInflows,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] decimal? TotalOutflows,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] decimal? NetCashFlow,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Currency,
    int TransactionCount,
    IReadOnlyList<BrokerageCashFlowEntryDto> Entries,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<BrokerageCashFlowCurrencyTotalDto>? CurrencyTotals = null,
    DateTimeOffset? SyncedAt = null)
{
    public BrokerageActivityCoverageReportDto? Coverage { get; init; }
    public Guid? LinkId { get; init; }
}

public sealed record BrokerageHouseholdAccountDto(
    Guid FundAccountId,
    string ProviderId,
    string ExternalAccountId,
    string DisplayName,
    BrokerageAccountKindDto AccountKind,
    WorkstationBrokerageSyncHealth Health,
    decimal? Cash,
    decimal? Equity,
    decimal? BuyingPower,
    string? Currency,
    DateTimeOffset SyncedAt,
    int PositionCount,
    int CashTransactionCount,
    IReadOnlyList<string> Warnings,
    WorkstationFinancialValueDto? CashValue = null,
    WorkstationFinancialValueDto? EquityValue = null,
    WorkstationFinancialValueDto? BuyingPowerValue = null,
    Guid? LinkId = null,
    string? Environment = null,
    bool HasDuplicateLink = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ComparisonAsOf = null);

public sealed record BrokerageHouseholdPositionDto(
    Guid FundAccountId,
    string ProviderId,
    string ExternalAccountId,
    BrokerageAccountKindDto AccountKind,
    string Symbol,
    decimal Quantity,
    decimal? AverageEntryPrice,
    decimal? MarketPrice,
    decimal? MarketValue,
    decimal? UnrealizedPnl,
    string AssetClass,
    WorkstationSecurityReference? Security,
    string? Description = null,
    string? PositionId = null,
    string? Currency = null,
    MarkFreshnessAssessmentDto? MarkFreshness = null,
    WorkstationFinancialValueDto? QuantityValue = null,
    WorkstationFinancialValueDto? AverageEntryPriceValue = null,
    WorkstationFinancialValueDto? MarketPriceValue = null,
    WorkstationFinancialValueDto? MarketValueAmount = null,
    WorkstationFinancialValueDto? UnrealizedPnlValue = null,
    string? QuantityUnit = null)
{
    /// <summary>Read-only evidence date. These positions are excluded from current holdings totals.</summary>
    public DateTimeOffset? ComparisonAsOf { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? AccruedInterest { get; init; }
    /// <summary>ProviderReported, CostDerived, or Unavailable; a cost proxy is not an observed mark.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ValuationBasis { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, AmountPassportReferenceDto>? AmountPassports { get; init; }
}

/// <summary>
/// Household cash and equity for the accounts reported in one currency. A total is null when any
/// account in the group did not report that balance; unknown balances are never counted as zero.
/// </summary>
public sealed record BrokerageHouseholdCurrencyTotalDto(
    string Currency,
    decimal? Cash,
    decimal? Equity,
    int AccountCount,
    WorkstationFinancialValueDto? CashValue = null,
    WorkstationFinancialValueDto? EquityValue = null);

/// <summary>
/// The synchronized brokerage household. Totals are grouped by currency and never summed across
/// currencies. Buying power is reported per account only, because each broker derives it from its
/// own margin regime and it cannot be added across accounts.
/// </summary>
public sealed record BrokerageHouseholdPortfolioDto(
    string ProviderId,
    DateTimeOffset AsOf,
    IReadOnlyList<BrokerageHouseholdCurrencyTotalDto> CurrencyTotals,
    IReadOnlyList<BrokerageHouseholdAccountDto> Accounts,
    IReadOnlyList<BrokerageHouseholdPositionDto> Positions,
    IReadOnlyList<string> Warnings);

/// <summary>Only observations in the stated currency. A missing figure is never a zero balance.</summary>
public sealed record FundAccountBrokerageBalanceSnapshotDto(
    decimal? Cash,
    decimal? Equity,
    decimal? BuyingPower,
    string Currency,
    decimal? MarginBalance);

public sealed record FundAccountBrokeragePositionDto(
    string Symbol,
    decimal Quantity,
    decimal? AverageEntryPrice,
    decimal? MarketPrice,
    decimal? MarketValue,
    decimal? UnrealizedPnl,
    string AssetClass,
    WorkstationSecurityReference? Security,
    string? Description = null,
    string? PositionId = null,
    string? Currency = null,
    MarkFreshnessAssessmentDto? MarkFreshness = null)
{
    /// <summary>Read-only evidence date. These positions are excluded from current holdings totals.</summary>
    public DateTimeOffset? ComparisonAsOf { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? AccruedInterest { get; init; }
    /// <summary>ProviderReported, CostDerived, or Unavailable; a cost proxy is not an observed mark.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ValuationBasis { get; init; }
}

/// <summary>Evidence only. A difference never changes the contract, risk, or the broker position.</summary>
public sealed record BrokerageContractDifferenceDto(
    Guid SecurityId,
    long SecurityVersion,
    string Symbol,
    string AssetClass,
    string Currency,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString)] decimal Quantity,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString)] decimal MarketPrice,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString)] decimal MarketValue,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString)] decimal StoredMultiplier,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString)] decimal ImpliedMultiplier);

public sealed record BrokerageContractReviewDto(
    Guid FundAccountId,
    Guid? LinkId,
    string ProviderId,
    DateTimeOffset SyncedAt,
    DateTimeOffset RetrievedAt,
    int PositionsScanned,
    int ContractsCompared,
    int ContractsSkipped,
    IReadOnlyList<BrokerageContractDifferenceDto> Differences);

public sealed record FundAccountBrokerageOrderDto(
    string OrderId,
    string? ClientOrderId,
    string Symbol,
    string Side,
    string Type,
    string Status,
    decimal Quantity,
    decimal FilledQuantity,
    decimal? LimitPrice,
    decimal? StopPrice,
    DateTimeOffset CreatedAt,
    DateTimeOffset? UpdatedAt = null);

public sealed record FundAccountBrokerageFillDto(
    string FillId,
    string? OrderId,
    string Symbol,
    string Side,
    decimal Quantity,
    decimal Price,
    DateTimeOffset FilledAt,
    string? Venue = null,
    decimal? Commission = null,
    decimal? RealizedPnl = null);

public sealed record FundAccountBrokerageCashTransactionDto(
    string TransactionId,
    string TransactionType,
    decimal Amount,
    string Currency,
    DateTimeOffset PostedAt,
    string? Symbol = null,
    string? Description = null)
{
    /// <summary>Category derived from the adapter's matching typed event, when present.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CanonicalCategory { get; init; }

    /// <summary>True only for a verified broker borrow fee or margin debit. Omission preserves old cash checksums.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsFinancingCharge { get; init; }
}

public sealed record FundAccountBrokerageCorporateActionDto(
    string EventId,
    string EventType,
    string? Symbol,
    DateOnly? EffectiveDate,
    DateOnly? ExDate,
    decimal? Amount = null,
    decimal? Quantity = null,
    decimal? Factor = null,
    string? Currency = null,
    string? Description = null);

public sealed record FundAccountBrokerageSyncActivityDto(
    Guid FundAccountId,
    WorkstationBrokerageAccountLinkDto Link,
    WorkstationBrokerageSyncStatusDto Status,
    FundAccountBrokerageBalanceSnapshotDto? Balance,
    IReadOnlyList<FundAccountBrokeragePositionDto> Positions,
    IReadOnlyList<FundAccountBrokerageOrderDto> Orders,
    IReadOnlyList<FundAccountBrokerageFillDto> Fills,
    IReadOnlyList<FundAccountBrokerageCashTransactionDto> CashTransactions,
    DateTimeOffset SyncedAt,
    string RawSnapshotPath,
    string ProjectionPath,
    IReadOnlyList<FundAccountBrokerageCorporateActionDto>? CorporateActions = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BrokerageAmountPassportSnapshotDto? AmountPassportSnapshot { get; init; }

    /// <summary>Provider-confirmed equivalent account identifiers, digested for household duplicate checks only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? AccountAliasDigests { get; init; }

    /// <summary>Binds a coverage claim to the retained cash rows for this sync.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CashHistoryChecksum { get; init; }

    /// <summary>Provider retrieval time retained even when no amount passport was requested.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? PortfolioRetrievedAt { get; init; }

    /// <summary>
    /// What the broker last reported about the account itself. Null on a view retained before this
    /// was recorded, and on a failed sync.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BrokerReportedAccountStateDto? AccountState { get; init; }
}

/// <summary>
/// The broker's own statement about one linked account at one time: its status, the permissions and
/// blocks it reported, and its headline balances. Every nullable member is null when the broker did
/// not report it, which is never the same as "no", "none" or zero. Nothing here is Meridian's
/// configuration or authorization.
/// </summary>
/// <param name="ReportedAt">
/// When the broker's account evidence was read. Null when the sync retained none.
/// </param>
/// <param name="MarginDebit">
/// What the broker's figures show is borrowed. Zero only when the broker's figures show there is no
/// loan. Null when they cannot show it either way, for example a multi-currency account whose only
/// cash figure is a net credit.
/// </param>
/// <param name="IsComplete">Whether the broker certified the whole portfolio snapshot as complete.</param>
public sealed record BrokerReportedAccountStateDto(
    Guid FundAccountId,
    string ProviderId,
    string ExternalAccountId,
    string? ConnectionId,
    DateTimeOffset SyncedAt,
    DateTimeOffset? ReportedAt,
    string? Status,
    string? MarginRegime,
    bool? TradingBlocked,
    bool? AccountBlocked,
    bool? TransfersBlocked,
    bool? ShortingEnabled,
    int? OptionsApprovedLevel,
    int? OptionsTradingLevel,
    IReadOnlyList<string> Restrictions,
    string? Currency,
    decimal? Cash,
    decimal? Equity,
    decimal? BuyingPower,
    decimal? MarginDebit,
    decimal? MaintenanceMargin,
    decimal? ExcessLiquidity,
    bool IsComplete,
    IReadOnlyList<string> CompletenessIssues)
{
    public Guid? LinkId { get; init; }

    /// <summary>
    /// The environment the account link states (for example paper or live). Null when the link
    /// states none; an unknown environment is never read as live or as paper.
    /// </summary>
    public string? Environment { get; init; }

    /// <summary>Cash the broker reported as settled. Null when it reported no settled figure.</summary>
    public decimal? SettledCash { get; init; }

    /// <summary>Cash the broker reported as not yet settled. Null when not reported; never derived from <see cref="Cash"/>.</summary>
    public decimal? UnsettledCash { get; init; }

    /// <summary>The broker's initial margin requirement. Null when not reported.</summary>
    public decimal? InitialMargin { get; init; }

    /// <summary>Regulation T buying power as the broker reported it. Capacity to buy, not cash and not a debt.</summary>
    public decimal? RegTBuyingPower { get; init; }

    /// <summary>The broker's special memorandum account balance. Null when not reported.</summary>
    public decimal? SpecialMemorandumAccount { get; init; }

    /// <summary>Market value of long positions as the broker reported it. Null when not reported.</summary>
    public decimal? LongMarketValue { get; init; }

    /// <summary>Market value of short positions as the broker reported it, with the broker's sign. Null when not reported.</summary>
    public decimal? ShortMarketValue { get; init; }

    /// <summary>
    /// True when the read carried stock-borrow or lending terms for this account: a borrow status,
    /// rate, cost or recall date. A short position alone is not a borrow term. False means none was
    /// reported, or the view predates this field; never "nothing borrowed".
    /// </summary>
    /// <remarks>
    /// A view retained before <see cref="BorrowAvailabilityReported"/> existed may be true because of an
    /// availability or collateral figure alone. The next sync replaces it.
    /// </remarks>
    public bool BorrowTermsReported { get; init; }

    /// <summary>
    /// True when the read stated a quantity available to borrow, zero included. False means none was
    /// reported, or the view predates this field; never "none available".
    /// </summary>
    public bool BorrowAvailabilityReported { get; init; }

    /// <summary>
    /// True when the read stated collateral against securities borrowed or lent, zero included. False
    /// means none was reported, or the view predates this field; never "nothing pledged".
    /// </summary>
    public bool CollateralReported { get; init; }
}

public sealed record BrokerageAmountPassportSnapshotDto(
    AmountPassportScopeDto Scope, DateTimeOffset CapturedAt, DateTimeOffset AsOf, string ContentHash, bool IsComplete)
{
    public bool ComparisonOnly { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<ProviderLedgerReconciliationStatusDto>))]
public enum ProviderLedgerReconciliationStatusDto
{
    Matched = 0,
    Breaks = 1,
    Blocked = 2
}

[JsonConverter(typeof(JsonStringEnumConverter<ProviderLedgerReconciliationCheckStatusDto>))]
public enum ProviderLedgerReconciliationCheckStatusDto
{
    Matched = 0,
    Break = 1,
    Blocked = 2
}

[JsonConverter(typeof(JsonStringEnumConverter<ProviderLedgerReconciliationBreakSignOffStateDto>))]
public enum ProviderLedgerReconciliationBreakSignOffStateDto
{
    Open = 0,
    Assigned = 1,
    SignedOff = 2
}

[JsonConverter(typeof(JsonStringEnumConverter<ProviderSecurityMasterPassportStatusDto>))]
public enum ProviderSecurityMasterPassportStatusDto
{
    Resolved = 0,
    Inferred = 1,
    Unresolved = 2,
    Blocked = 3
}

public sealed record ProviderLedgerReconciliationRequestDto(
    decimal AmountTolerance = 0.01m,
    int ProviderStaleAfterMinutes = 30,
    string? RequestedBy = null,
    string? DefaultBreakOwner = null,
    IReadOnlyList<string>? SignedOffBreakKeys = null,
    string? SignedOffBy = null,
    string? OperationId = null);

public sealed record ProviderLedgerReconciliationCheckDto(
    string CheckId,
    string Label,
    ProviderLedgerReconciliationCheckStatusDto Status,
    ReconciliationBreakCategory Category,
    string ExpectedSource,
    string ActualSource,
    decimal? ExpectedAmount,
    decimal? ActualAmount,
    decimal? Variance,
    ReconciliationBreakSeverity Severity,
    string Reason);

public sealed record ProviderLedgerReconciliationBreakDto(
    string BreakId,
    string CheckId,
    string Code,
    ReconciliationBreakCategory Category,
    ReconciliationBreakSeverity Severity,
    string ExpectedSource,
    string ActualSource,
    decimal? ExpectedAmount,
    decimal? ActualAmount,
    decimal? Variance,
    string Reason,
    string? Symbol = null,
    string? EvidenceLink = null,
    string? BreakKey = null,
    string? Owner = null,
    decimal? Tolerance = null,
    DateTimeOffset? FirstObservedAt = null,
    DateTimeOffset? LastObservedAt = null,
    int AgeMinutes = 0,
    ProviderLedgerReconciliationBreakSignOffStateDto SignOffState = ProviderLedgerReconciliationBreakSignOffStateDto.Open,
    string? SignedOffBy = null,
    DateTimeOffset? SignedOffAt = null);

public sealed record ProviderLedgerReconciliationSummaryDto(
    Guid ReconciliationRunId,
    Guid AccountId,
    DateTimeOffset CreatedAt,
    ProviderLedgerReconciliationStatusDto Status,
    int TotalChecks,
    int MatchedChecks,
    int BreakCount,
    int SecurityIssueCount,
    decimal AmountTolerance,
    int ProviderStaleAfterMinutes,
    string? ProviderId,
    string? ExternalAccountId,
    DateTimeOffset? ProviderSyncedAt,
    DateOnly? InternalAsOfDate,
    string? DetailPath = null,
    int OpenBreakCount = 0,
    int SignedOffBreakCount = 0,
    int OldestBreakAgeMinutes = 0);

public sealed record ProviderSecurityMasterPassportDto(
    string Symbol,
    string ProviderId,
    string ExternalAccountId,
    DateTimeOffset ProviderSyncedAt,
    bool ProviderIsStale,
    string AssetClass,
    string? Currency,
    string? PositionId,
    Guid? SecurityId,
    string? SecurityDisplayName,
    SecurityStatusDto? SecurityStatus,
    ProviderSecurityMasterPassportStatusDto Status,
    decimal ConfidenceScore,
    string ResolutionSource,
    IReadOnlyList<string> IdentifierConflicts,
    IReadOnlyList<string> ValidationIssueCodes,
    IReadOnlyList<string> OverrideHistory,
    DateTimeOffset ObservedAt,
    int FreshnessMinutes,
    string Reason,
    string? ResolvedAssetClass = null);

public sealed record ProviderShadowBookComparisonLineDto(
    string Dimension,
    string Label,
    string InternalSource,
    string ProviderSource,
    decimal? InternalAmount,
    decimal? ProviderAmount,
    decimal? Variance,
    ProviderLedgerReconciliationCheckStatusDto Status,
    string Reason);

public sealed record ProviderShadowBookComparisonDto(
    Guid AccountId,
    DateTimeOffset CreatedAt,
    string Currency,
    int ComparableLineCount,
    int MatchedLineCount,
    int BreakLineCount,
    int UnavailableLineCount,
    IReadOnlyList<ProviderShadowBookComparisonLineDto> Lines);

public sealed record ProviderCorporateActionReadinessLineDto(
    string Dimension,
    string Label,
    ProviderLedgerReconciliationCheckStatusDto Status,
    string RequiredFeed,
    string EvidenceSource,
    int Count,
    string Reason);

public sealed record ProviderCorporateActionEvidenceCandidateDto(
    string CandidateId,
    string CandidateType,
    string? Symbol,
    Guid? SecurityId,
    string? SecurityDisplayName,
    ProviderLedgerReconciliationCheckStatusDto Status,
    string RequiredFeed,
    string EvidenceSource,
    string ProviderId,
    string ExternalAccountId,
    string? ProviderEventId,
    DateTimeOffset ObservedAt,
    decimal? Amount,
    decimal? Quantity,
    string? Currency,
    string Reason);

public sealed record ProviderCorporateActionLedgerEffectDto(
    string CandidateId,
    string CandidateType,
    string? Symbol,
    Guid? SecurityId,
    string? ProviderEventId,
    string LedgerEffectKind,
    DateOnly? EffectiveDate,
    decimal? Factor,
    decimal? CashAmount,
    decimal? PrincipalAmount,
    decimal? IncomeAmount,
    string? Currency,
    ProviderLedgerReconciliationCheckStatusDto Status,
    string Reason,
    IReadOnlyList<ExpectedJournalPreviewLineDto> JournalLines);

public sealed record ProviderSecurityMasterScheduleFeedDto(
    string FeedId,
    string CandidateId,
    string CandidateType,
    string FeedKind,
    string RequiredFeed,
    string EvidenceSource,
    string ProviderId,
    string ExternalAccountId,
    string? ProviderEventId,
    string? Symbol,
    Guid? SecurityId,
    DateOnly? EffectiveDate,
    decimal? Factor,
    decimal? CashAmount,
    decimal? PrincipalAmount,
    decimal? IncomeAmount,
    string? Currency,
    string LedgerEffectKind,
    ProviderLedgerReconciliationCheckStatusDto Status,
    bool CanUpdateSecurityMaster,
    bool CanSupportLedgerValuation,
    string Reason);

public sealed record ProviderCorporateActionReadinessDto(
    bool ProviderCorporateActionsRoutable,
    ProviderLedgerReconciliationCheckStatusDto Status,
    int PositionCount,
    int SecurityResolvedCount,
    int EquityPositionCount,
    int FixedIncomeOrStructuredPositionCount,
    int FactorScheduleCandidateCount,
    int IncomeCashTransactionCount,
    int DividendCashTransactionCount,
    int InterestCashTransactionCount,
    IReadOnlyList<string> RequiredFeeds,
    IReadOnlyList<string> MissingFeeds,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> EvidenceLinks,
    IReadOnlyList<ProviderCorporateActionReadinessLineDto> Lines,
    int ProviderCorporateActionEventCount = 0,
    int FactorScheduleEventCount = 0,
    bool FactorScheduleRoutable = false,
    int LoanScheduleEventCount = 0)
{
    public IReadOnlyList<ProviderCorporateActionEvidenceCandidateDto> EvidenceCandidates { get; init; } = [];

    public IReadOnlyList<ProviderCorporateActionLedgerEffectDto> LedgerEffects { get; init; } = [];

    public IReadOnlyList<ProviderSecurityMasterScheduleFeedDto> SecurityMasterScheduleFeeds { get; init; } = [];

    public int PrincipalCashTransactionCount { get; init; }

    public int AmortizationScheduleEventCount { get; init; }
}

public sealed record ProviderLedgerReconciliationDetailDto(
    ProviderLedgerReconciliationSummaryDto Summary,
    IReadOnlyList<ProviderLedgerReconciliationCheckDto> Checks,
    IReadOnlyList<ProviderLedgerReconciliationBreakDto> Breaks,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> EvidenceLinks,
    IReadOnlyList<ProviderSecurityMasterPassportDto>? SecurityMasterPassports = null,
    ProviderShadowBookComparisonDto? ShadowBookComparison = null,
    ProviderCorporateActionReadinessDto? CorporateActionReadiness = null,
    VerifiedOperationOutcome? Outcome = null);

[JsonConverter(typeof(JsonStringEnumConverter<FundAccountCloseReadinessStatusDto>))]
public enum FundAccountCloseReadinessStatusDto
{
    Ready = 0,
    ReviewRequired = 1,
    Blocked = 2
}

public sealed record FundAccountCloseReadinessComponentDto(
    string Key,
    string Label,
    FundAccountCloseReadinessStatusDto Status,
    int Score,
    int Weight,
    string Severity,
    string Reason,
    string? RouteHint = null,
    string? EvidenceLink = null)
{
    public string BlockingReason => Reason;
}

public sealed record FundAccountCloseReadinessBlockerDto(
    string Code,
    string Category,
    string Severity,
    string Message,
    string? RouteHint = null,
    string? EvidenceLink = null);

public sealed record FundAccountCloseReadinessActionDto(
    string Code,
    string Label,
    string Severity,
    string? RouteHint = null);

public sealed record FundAccountCloseReadinessDto(
    Guid AccountId,
    DateTimeOffset EvaluatedAtUtc,
    FundAccountCloseReadinessStatusDto Status,
    bool IsReadyToClose,
    int Score,
    DateTimeOffset? LatestProviderSyncedAt,
    DateOnly? LatestLedgerAsOfDate,
    Guid? LatestReconciliationRunId,
    IReadOnlyList<FundAccountCloseReadinessComponentDto> Components,
    IReadOnlyList<FundAccountCloseReadinessBlockerDto> Blockers,
    IReadOnlyList<FundAccountCloseReadinessActionDto> NextActions);
