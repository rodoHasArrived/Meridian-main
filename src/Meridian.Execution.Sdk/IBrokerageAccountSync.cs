using System.Text.Json.Serialization;

namespace Meridian.Execution.Sdk;

/// <summary>
/// For read adapters whose endpoint can switch between environments. This is the adapter's
/// current request destination, not permission to submit an order or an account entitlement.
/// </summary>
public interface IBrokerageSyncEnvironment
{
    string SyncEnvironment { get; }
}

/// <summary>Opaque connection epoch; changes revoke portfolio evidence without exposing credentials.</summary>
public interface IBrokerageConnectionState
{
    long ConnectionGeneration { get; }
    bool IsExecutionStreamHealthy { get; }
    string? ScopeIdentity { get; }

    /// <summary>True only for a connected, verified paper trading session.</summary>
    bool IsVerifiedPaperSession => false;

    /// <summary>The single externally verified dispatch account, absent for ambiguous sessions.</summary>
    string? VerifiedDispatchAccountId => null;
}

/// <summary>
/// Implemented by a gateway whose broker gives one account more than one identifier (for example
/// an operator-visible account number and an internal id). The gateway reports one of them as the
/// account's identity and recognizes the others, so a link retained under an older identifier is
/// neither refused nor mistaken for a second account.
/// </summary>
public interface IBrokerageAccountIdentity
{
    /// <summary>True when <paramref name="externalAccountId"/> names the account this gateway is connected to.</summary>
    bool IdentifiesConnectedAccount(string externalAccountId);
}

/// <summary>
/// Enumerates brokerage or custodian accounts that can be imported into Meridian's
/// read-side Portfolio, ledger, and Accounting workflows.
/// </summary>
public interface IBrokerageAccountCatalog
{
    string ProviderId { get; }

    string ProviderDisplayName { get; }

    Task<IReadOnlyList<BrokerageExternalAccountDto>> GetAccountsAsync(CancellationToken ct = default);
}

/// <summary>
/// Reads point-in-time account, balance, and position state from a brokerage or custodian.
/// </summary>
public interface IBrokeragePortfolioSync
{
    string ProviderId { get; }

    Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(
        string externalAccountId,
        CancellationToken ct = default);
}

/// <summary>
/// Reads recent orders, fills, and cash movements from a brokerage or custodian.
/// </summary>
public interface IBrokerageActivitySync
{
    string ProviderId { get; }

    Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(
        string externalAccountId,
        DateTimeOffset? since = null,
        CancellationToken ct = default);

    /// <summary>
    /// Reads activity inside an exact half-open window. Providers that cannot enforce the upper
    /// bound fail closed instead of silently widening a governed statement period.
    /// </summary>
    Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(
        string externalAccountId,
        DateTimeOffset? since,
        DateTimeOffset? untilExclusive,
        CancellationToken ct = default)
    {
        if (untilExclusive.HasValue)
        {
            throw new NotSupportedException(
                $"Brokerage activity provider '{ProviderId}' does not support an exact upper time bound.");
        }

        return GetActivitySnapshotAsync(externalAccountId, since, ct);
    }
}

/// <summary>Well-known keys of <see cref="BrokerageExternalAccountDto.Metadata"/>.</summary>
public static class BrokerageExternalAccountMetadata
{
    /// <summary>
    /// Comma-separated identifiers the provider also uses for the same account. A link retained
    /// under one of them still refers to this catalog entry.
    /// </summary>
    public const string AccountIdAliases = "accountIdAliases";
}

public sealed record BrokerageExternalAccountDto(
    string ProviderId,
    string AccountId,
    string DisplayName,
    string Status,
    string Currency,
    DateTimeOffset RetrievedAt,
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record BrokeragePortfolioSnapshotDto(
    BrokerageExternalAccountDto Account,
    BrokerageBalanceSnapshotDto Balance,
    IReadOnlyList<BrokeragePositionSnapshotDto> Positions,
    DateTimeOffset RetrievedAt,
    BrokerageAccountSnapshotDto? AccountSnapshot = null,
    IReadOnlyList<BrokerageTaxLotSnapshotDto>? TaxLots = null,
    IReadOnlyList<BrokerageBorrowPositionSnapshotDto>? BorrowPositions = null,
    bool IsComplete = false,
    IReadOnlyList<string>? CompletenessIssues = null)
{
    /// <summary>Read-only cross-check. Excluded from aggregate balances, accounting history and live readiness.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ComparisonOnly { get; init; }
}

/// <summary>
/// Missing or invalid provider evidence. The legacy numeric fields remain non-nullable for
/// wire compatibility. A flagged field is a placeholder even when its numeric value is zero.
/// </summary>
[Flags]
public enum BrokerageBalanceGaps
{
    None = 0,
    Cash = 1,
    Equity = 2,
    BuyingPower = 4,
    Currency = 8
}

/// <summary>
/// Use the reported values for financial reads. Without a denomination, none of the amounts
/// can be attributed to a currency. Legacy snapshots carry no field-level gap evidence.
/// </summary>
/// <param name="MarginBalance">
/// The broker margin debit (amount owed), positive. Null means the broker's figures do not show
/// it, which is not the same as owing nothing; only a broker report of no debit is zero.
/// </param>
public sealed record BrokerageBalanceSnapshotDto(
    decimal Cash,
    decimal Equity,
    decimal BuyingPower,
    string Currency,
    decimal? MarginBalance = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public BrokerageBalanceGaps Gaps { get; init; }

    [JsonIgnore] public string? ReportedCurrency => Gaps.HasFlag(BrokerageBalanceGaps.Currency) || string.IsNullOrWhiteSpace(Currency) ? null : Currency;
    [JsonIgnore] public decimal? ReportedCash => ReportedCurrency is null || Gaps.HasFlag(BrokerageBalanceGaps.Cash) ? null : Cash;
    [JsonIgnore] public decimal? ReportedEquity => ReportedCurrency is null || Gaps.HasFlag(BrokerageBalanceGaps.Equity) ? null : Equity;
    [JsonIgnore] public decimal? ReportedBuyingPower => ReportedCurrency is null || Gaps.HasFlag(BrokerageBalanceGaps.BuyingPower) ? null : BuyingPower;

    public static BrokerageBalanceGaps IdentifyGaps(decimal? cash, decimal? equity, decimal? buyingPower, string? currency) =>
        (cash.HasValue ? BrokerageBalanceGaps.None : BrokerageBalanceGaps.Cash)
        | (equity.HasValue ? BrokerageBalanceGaps.None : BrokerageBalanceGaps.Equity)
        | (buyingPower.HasValue ? BrokerageBalanceGaps.None : BrokerageBalanceGaps.BuyingPower)
        | (string.IsNullOrWhiteSpace(currency) ? BrokerageBalanceGaps.Currency : BrokerageBalanceGaps.None);
}

/// <summary>Amounts a broker omitted. Legacy numeric fields remain readable by existing integrations.</summary>
[Flags]
public enum BrokeragePositionGaps
{
    None = 0,
    AverageEntryPrice = 1,
    MarketPrice = 2,
    MarketValue = 4,
    UnrealizedPnl = 8
}

public sealed record BrokeragePositionSnapshotDto(
    string Symbol,
    decimal Quantity,
    decimal AverageEntryPrice,
    decimal MarketPrice,
    decimal MarketValue,
    decimal UnrealizedPnl,
    string AssetClass,
    string? Description = null,
    string? PositionId = null,
    string? Currency = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public BrokeragePositionGaps Gaps { get; init; }

    [JsonIgnore] public decimal? ReportedAverageEntryPrice => Gaps.HasFlag(BrokeragePositionGaps.AverageEntryPrice) ? null : AverageEntryPrice;
    [JsonIgnore] public decimal? ReportedMarketPrice => Gaps.HasFlag(BrokeragePositionGaps.MarketPrice) ? null : MarketPrice;
    [JsonIgnore] public decimal? ReportedMarketValue => Gaps.HasFlag(BrokeragePositionGaps.MarketValue) ? null : MarketValue;
    [JsonIgnore] public decimal? ReportedUnrealizedPnl => Gaps.HasFlag(BrokeragePositionGaps.UnrealizedPnl) ? null : UnrealizedPnl;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? AccruedInterest { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public BrokeragePositionValuationBasis ValuationBasis { get; init; } = BrokeragePositionValuationBasis.Unavailable;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UnderlyingSymbol { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? Expiration { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Strike { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Right { get; init; }
}

/// <summary>Whether the value is an observed mark or a cost-derived placeholder.</summary>
public enum BrokeragePositionValuationBasis { Unavailable, ProviderReported, CostDerived }

/// <summary>UTC bounds actually read by the provider, including the start and excluding the end.
/// This is retrieval evidence, independent of event watermarks, posting finality and settlement.</summary>
public sealed record BrokerageActivityCoverageDto(DateTimeOffset FromInclusive, DateTimeOffset UntilExclusive);

public sealed record BrokerageActivitySnapshotDto(
    string ProviderId,
    string AccountId,
    DateTimeOffset RetrievedAt,
    IReadOnlyList<BrokerageOrderSnapshotDto> Orders,
    IReadOnlyList<BrokerageFillSnapshotDto> Fills,
    IReadOnlyList<BrokerageCashTransactionDto> CashTransactions,
    IReadOnlyList<BrokerageCorporateActionSnapshotDto>? CorporateActions = null,
    IReadOnlyList<BrokerageActivityEventDto>? Activities = null,
    BrokerageActivityCursorDto? Cursor = null)
{
    /// <summary>False for execution-only feeds. An empty fill feed cannot attest to zero cash movements.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CashTransactionsSupported { get; init; }

    /// <summary>Only complete, explicitly cash-capable reads may establish a bounded history window.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BrokerageActivityCoverageDto? Coverage { get; init; }
}

/// <summary>Broker-neutral margin regime reported for an external account.</summary>
public enum BrokerageMarginRegime
{
    Unknown = 0,
    Cash = 1,
    RegulationT = 2,
    PortfolioMargin = 3,
    Other = 4
}

/// <summary>
/// Canonical point-in-time external account evidence. Nullable monetary fields mean the provider
/// did not report the value; callers must not reinterpret absence as zero.
/// </summary>
public sealed record BrokerageAccountSnapshotDto(
    string ProviderId,
    string AccountId,
    DateTimeOffset AsOf,
    string Currency,
    string Status,
    BrokerageMarginRegime MarginRegime,
    decimal Cash,
    decimal Equity,
    decimal BuyingPower,
    decimal? SettledCash = null,
    decimal? UnsettledCash = null,
    decimal? LongMarketValue = null,
    decimal? ShortMarketValue = null,
    decimal? RegTBuyingPower = null,
    decimal? InitialMargin = null,
    decimal? MaintenanceMargin = null,
    decimal? LastMaintenanceMargin = null,
    decimal? ExcessLiquidity = null,
    decimal? SpecialMemorandumAccount = null,
    decimal? MarginLoan = null,
    decimal? Multiplier = null,
    bool? TradingBlocked = null,
    bool TransfersBlocked = false,
    bool AccountBlocked = false,
    // Null means the provider did not report short permission; it is not the same as "disabled".
    bool? ShortingEnabled = null,
    int? OptionsApprovedLevel = null,
    int? OptionsTradingLevel = null,
    IReadOnlyList<string>? Restrictions = null,
    IReadOnlyDictionary<string, string>? SourceAttributes = null)
{
    /// <summary>Balance gaps do not erase independently reported account restrictions.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public BrokerageBalanceGaps Gaps { get; init; }

    [JsonIgnore] public string? ReportedCurrency => Gaps.HasFlag(BrokerageBalanceGaps.Currency) || string.IsNullOrWhiteSpace(Currency) ? null : Currency;
    [JsonIgnore] public decimal? ReportedCash => ReportedCurrency is null || Gaps.HasFlag(BrokerageBalanceGaps.Cash) ? null : Cash;
    [JsonIgnore] public decimal? ReportedEquity => ReportedCurrency is null || Gaps.HasFlag(BrokerageBalanceGaps.Equity) ? null : Equity;
    [JsonIgnore] public decimal? ReportedBuyingPower => ReportedCurrency is null || Gaps.HasFlag(BrokerageBalanceGaps.BuyingPower) ? null : BuyingPower;
}

/// <summary>High-level economic category shared by provider activity feeds.</summary>
public enum BrokerageActivityCategory
{
    Other = 0,
    Trade = 1,
    Cash = 2,
    Fee = 3,
    Interest = 4,
    Dividend = 5,
    Transfer = 6,
    Journal = 7,
    CorporateAction = 8,
    OptionLifecycle = 9,
    Borrow = 10,
    Tax = 11
}

/// <summary>Canonical subtype for provider financial-state activity.</summary>
public enum BrokerageActivitySubtype
{
    Other = 0,
    TradeFill = 1,
    TradeCorrection = 2,
    TradeBust = 3,
    CashDeposit = 4,
    CashWithdrawal = 5,
    Fee = 6,
    CryptoFee = 7,
    PassThroughCharge = 8,
    PassThroughRebate = 9,
    CreditInterest = 10,
    MarginInterest = 11,
    BorrowFee = 12,
    BorrowRebate = 13,
    CashDividend = 14,
    StockDividend = 15,
    CapitalGainDistribution = 16,
    ReturnOfCapital = 17,
    DividendWithholding = 18,
    CashTransfer = 19,
    SecurityTransfer = 20,
    AcatsCash = 21,
    AcatsSecurity = 22,
    CashJournal = 23,
    SecurityJournal = 24,
    OptionAssignment = 25,
    OptionExercise = 26,
    OptionExpiration = 27,
    StockSplit = 28,
    Merger = 29,
    Spinoff = 30,
    SymbolChange = 31,
    Reorganization = 32,
    TaxWithholding = 33
}

/// <summary>One canonical provider activity with retained vendor code and correction lineage.</summary>
public sealed record BrokerageActivityEventDto(
    string EventId,
    string ProviderCode,
    BrokerageActivityCategory Category,
    BrokerageActivitySubtype Subtype,
    DateTimeOffset EffectiveAt,
    string Currency,
    decimal NetAmount,
    string? Symbol = null,
    decimal? Quantity = null,
    decimal? Price = null,
    string? OrderId = null,
    string? RelatedEventId = null,
    string? Description = null,
    BrokerageOptionLifecycleSnapshotDto? Option = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>Well-known keys in <see cref="BrokerageActivityEventDto.Metadata"/>.</summary>
public static class BrokerageActivityMetadataKeys
{
    /// <summary>External account the event belongs to, when one delivery covers several accounts.</summary>
    public const string AccountId = "accountId";

    /// <summary>
    /// The provider report section the event was read from (for example <c>InterestAccrual</c> or
    /// <c>InterestDetail</c>). Readers use it to tell an accrued amount from a charged one.
    /// </summary>
    public const string SourceSection = "sourceSection";

    /// <summary>The provider's own activity code, present on events read from a cash activity feed.</summary>
    public const string ProviderActivityCode = "providerActivityCode";
}

/// <summary>Completeness evidence for one provider activity retrieval.</summary>
public sealed record BrokerageActivityCursorDto(
    string? LastEventId,
    DateTimeOffset? HighWatermark,
    int PageCount,
    int SourceRecordCount,
    bool IsComplete);

/// <summary>Typed option exercise, assignment, expiration, or trade evidence.</summary>
public sealed record BrokerageOptionLifecycleSnapshotDto(
    string ContractId,
    string? UnderlyingSymbol,
    string? OptionType,
    decimal? StrikePrice,
    DateOnly? ExpirationDate,
    decimal? ContractMultiplier,
    string? LifecycleAction,
    string? StrategyId = null,
    string? LegId = null);

public enum BrokerageBorrowStatus
{
    Unknown = 0,
    EasyToBorrow = 1,
    HardToBorrow = 2,
    LocateRequired = 3,
    Located = 4,
    Recalled = 5,
    Unavailable = 6
}

/// <summary>Provider-reported stock-borrow or securities-lending state.</summary>
public sealed record BrokerageBorrowPositionSnapshotDto(
    string Symbol,
    decimal Quantity,
    BrokerageBorrowStatus Status,
    string Currency,
    decimal? AvailableQuantity = null,
    decimal? BorrowRate = null,
    decimal? DailyCost = null,
    decimal? Collateral = null,
    DateOnly? RecallDate = null,
    string SourceAuthority = "ProviderReported",
    string? AccountId = null);

/// <summary>Provider-reported or explicitly calculated tax-lot evidence.</summary>
public sealed record BrokerageTaxLotSnapshotDto(
    string LotId,
    string Symbol,
    DateOnly AcquiredDate,
    decimal Quantity,
    decimal CostBasis,
    string Currency,
    decimal? UnitCost = null,
    decimal? MarketValue = null,
    decimal? UnrealizedPnl = null,
    string SourceAuthority = "ProviderReported",
    string? AccountId = null);

public sealed record BrokerageOrderSnapshotDto(
    string OrderId,
    string? ClientOrderId,
    string Symbol,
    OrderSide Side,
    OrderType Type,
    OrderStatus Status,
    decimal Quantity,
    decimal FilledQuantity,
    decimal? LimitPrice,
    decimal? StopPrice,
    DateTimeOffset CreatedAt,
    DateTimeOffset? UpdatedAt = null);

public sealed record BrokerageFillSnapshotDto(
    string FillId,
    string? OrderId,
    string Symbol,
    OrderSide Side,
    decimal Quantity,
    decimal Price,
    DateTimeOffset FilledAt,
    string? Venue = null,
    decimal? Commission = null,
    decimal? RealizedPnl = null);

public sealed record BrokerageCashTransactionDto(
    string TransactionId,
    string TransactionType,
    decimal Amount,
    string Currency,
    DateTimeOffset PostedAt,
    string? Symbol = null,
    string? Description = null);

public sealed record BrokerageCorporateActionSnapshotDto(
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
