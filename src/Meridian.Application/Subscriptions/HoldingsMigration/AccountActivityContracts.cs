using Meridian.Contracts.Ledger;
using System.Text.Json.Serialization;

namespace Meridian.Application.Subscriptions.HoldingsMigration;

/// <summary>
/// The Meridian-native, versioned account-activity exchange contract
/// (<c>meridian.account-activity</c> v1). One row is one external transaction of one account:
/// a trade, an income or fee cash movement, an external cash movement, a security transfer, or a
/// corporate action that changes the units held.
/// It complements the opening-state holdings contract: an opening snapshot plus the activity after
/// it can be rolled forward and reconciled against a closing snapshot. The contract carries only the
/// activity a file supplies; it never claims that an account's history is complete.
/// </summary>
public static class AccountActivitySchema
{
    public const string SchemaId = "meridian.account-activity";
    public const int SchemaVersion = 1;
    public const string CanonicalProfileId = "meridian-account-activity-v1";
    public const string OfxProfileId = "meridian-account-activity-ofx-v1";
    public const string HistoryClaim = "SuppliedActivityOnly";

    public const string SchemaVersionField = "schema_version";
    public const string ActivityType = "activity_type";
    public const string AccountId = "account_id";
    public const string TradeDate = "trade_date";
    public const string SettlementDate = "settlement_date";
    public const string InstrumentIdType = "instrument_id_type";
    public const string InstrumentId = "instrument_id";
    public const string Quantity = "quantity";
    public const string Price = "price";
    public const string GrossAmount = "gross_amount";
    public const string Fees = "fees";
    public const string NetCashAmount = "net_cash_amount";
    public const string Currency = "currency";
    public const string SourceTransactionId = "source_transaction_id";
    public const string SourceRevision = "source_revision";
    public const string SplitFrom = "split_from";
    public const string SplitTo = "split_to";

    /// <summary>
    /// Optional ratio of a <c>corporate_action</c> row: every <c>split_from</c> units held became
    /// <c>split_to</c>. The canonical export writes these columns only when a row states them.
    /// </summary>
    public static readonly IReadOnlyList<string> SplitFields = [SplitFrom, SplitTo];

    public static readonly IReadOnlyDictionary<string, string> ComponentFields = new Dictionary<string, string>
    {
        ["principal"] = AccountingEconomicComponents.Principal,
        ["accrued_interest"] = AccountingEconomicComponents.AccruedInterest,
        ["interest"] = AccountingEconomicComponents.Interest,
        ["commission"] = AccountingEconomicComponents.Commission,
        ["withholding_tax"] = AccountingEconomicComponents.WithholdingTax,
        ["other_fees"] = AccountingEconomicComponents.Fee
    };

    /// <summary>Columns written by the canonical export, in order.</summary>
    public static readonly IReadOnlyList<string> CanonicalColumns =
    [
        SchemaVersionField, ActivityType, AccountId, TradeDate, SettlementDate, InstrumentIdType, InstrumentId,
        Quantity, Price, GrossAmount, Fees, NetCashAmount, Currency, SourceTransactionId, SourceRevision
    ];

    /// <summary>Typed cells and column meanings for the canonical <c>.xlsx</c> export.</summary>
    public static readonly ExchangeWorkbookLayout WorkbookLayout = new(
        "activity",
        new HashSet<string>(ComponentFields.Keys, StringComparer.Ordinal) { Quantity, Price, GrossAmount, Fees, NetCashAmount, SourceRevision, SplitFrom, SplitTo },
        new HashSet<string>(StringComparer.Ordinal) { TradeDate, SettlementDate },
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [SchemaVersionField] = "Contract version (1). Other versions are rejected, never reinterpreted.",
            [ActivityType] = "buy, sell, dividend, interest, fee, deposit, withdrawal, transfer_in, transfer_out, loan_repayment or corporate_action.",
            [AccountId] = "External account identifier. One account per file.",
            [TradeDate] = "Trade (or booking) date.",
            [SettlementDate] = "Settlement date. Empty means unknown; never before the trade date.",
            [InstrumentIdType] = "TICKER, ISIN, CUSIP, ... Empty for deposits and withdrawals.",
            [InstrumentId] = "Instrument identifier.",
            [Quantity] = "Units, as a magnitude; the activity type states direction. On a corporate_action, the signed change in units held.",
            [Price] = "Observed price per unit.",
            [GrossAmount] = "Gross consideration or income, as a magnitude.",
            ["principal"] = "Clean purchase amount or loan principal collected.",
            ["accrued_interest"] = "Purchased interest or interest already accrued and collected.",
            ["interest"] = "Interest income not previously recognized.",
            ["commission"] = "Broker commission. Supply zero for a commission-free bond purchase.",
            ["withholding_tax"] = "Tax withheld at source.",
            ["other_fees"] = "Other charges excluding commissions and withholding.",
            [Fees] = "Fees and commissions, as a magnitude. Empty means unknown, never zero.",
            [NetCashAmount] = "Net cash effect, inflow-positive: a buy is negative.",
            [Currency] = "ISO 4217 currency of the cash amounts. Never converted.",
            [SourceTransactionId] = "The source system's stable transaction identity. Kept as text.",
            [SourceRevision] = "Whole-number source revision. Raise it to submit a correction.",
            [SplitFrom] = "Corporate action ratio: units held before, for example 1.",
            [SplitTo] = "Corporate action ratio: units they became, for example 4."
        });

    /// <summary>Every field a mapping profile may bind to a source column.</summary>
    public static readonly IReadOnlySet<string> MappableFields = new HashSet<string>(CanonicalColumns.Concat(ComponentFields.Keys).Concat(SplitFields), StringComparer.Ordinal);

    /// <summary>
    /// Context fields a profile may declare as a file-wide constant. Types, dates, quantities,
    /// amounts and transaction identities are never defaultable.
    /// </summary>
    public static readonly IReadOnlySet<string> ConstantFields = new HashSet<string>(StringComparer.Ordinal)
    {
        AccountId, InstrumentIdType, Currency
    };

    /// <summary>
    /// Fields every profile must bind. Type-specific fields (quantity, instrument, net cash) are
    /// required row by row, so a cash-only source need not carry instrument columns.
    /// </summary>
    public static readonly IReadOnlyList<string> RequiredFields =
        [ActivityType, AccountId, TradeDate, Currency, SourceTransactionId];

    /// <summary>The canonical activity vocabulary profiles map source codes onto.</summary>
    public static readonly IReadOnlyDictionary<string, AccountActivityType> Vocabulary =
        new Dictionary<string, AccountActivityType>(StringComparer.Ordinal)
        {
            ["buy"] = AccountActivityType.Buy,
            ["sell"] = AccountActivityType.Sell,
            ["dividend"] = AccountActivityType.Dividend,
            ["interest"] = AccountActivityType.Interest,
            ["fee"] = AccountActivityType.Fee,
            ["deposit"] = AccountActivityType.Deposit,
            ["withdrawal"] = AccountActivityType.Withdrawal,
            ["transfer_in"] = AccountActivityType.TransferIn,
            ["transfer_out"] = AccountActivityType.TransferOut,
            ["loan_repayment"] = AccountActivityType.LoanRepayment,
            ["corporate_action"] = AccountActivityType.CorporateAction
        };

    public static string Code(AccountActivityType type) => Vocabulary.First(pair => pair.Value == type).Key;
}

public enum AccountActivityType { Buy, Sell, Dividend, Interest, Fee, Deposit, Withdrawal, TransferIn, TransferOut, LoanRepayment, CorporateAction }

/// <summary>
/// How a source states the direction of its net cash amount. There is no default: the same
/// <c>-1005.00</c> means money leaving the account in one system and money arriving in another.
/// </summary>
public enum ActivityCashSignConvention
{
    /// <summary>Positive is cash arriving in the account; negative is cash leaving it.</summary>
    InflowPositive,
    /// <summary>Positive is cash leaving the account (debit-style statements); negative is cash arriving.</summary>
    OutflowPositive,
    /// <summary>Amounts are magnitudes; the activity type alone states the direction.</summary>
    UnsignedByActivityType
}

/// <summary>Which date places a cash movement inside a roll-forward window.</summary>
public enum ActivityCashDateBasis { TradeDate, SettlementDate }

/// <summary>
/// A reusable, revisioned mapping from one external system's transaction export to the v1
/// contract. Activity codes are translated through an explicit value map; nothing is inferred from
/// field names and no expression is evaluated.
/// </summary>
public sealed record AccountActivityProfile(
    string ProfileId,
    string SourceSystem,
    IReadOnlyDictionary<string, string> Columns,
    ActivityCashSignConvention? CashSign,
    string DateFormat = "yyyy-MM-dd",
    HoldingsDecimalConvention DecimalConvention = HoldingsDecimalConvention.Point,
    IReadOnlyDictionary<string, string>? Constants = null,
    IReadOnlyDictionary<string, string>? ActivityTypeValues = null,
    char Delimiter = ',');

public sealed record AccountActivityProfileRecord(
    AccountActivityProfile Profile, int Revision, string ProfileHash, string SavedBy, DateTimeOffset SavedAtUtc);

public enum ActivityRowDisposition
{
    /// <summary>Interpreted without a blocking diagnostic.</summary>
    Accepted,
    /// <summary>Blocked by a row diagnostic; nothing about it is retained except the evidence.</summary>
    Rejected,
    /// <summary>An exact repeat (identity, revision and content) of an earlier row in the same file.</summary>
    Duplicate,
    /// <summary>An earlier revision of a transaction that a later row in the same file revises.</summary>
    Superseded
}

/// <summary>How an accepted row relates to the activity already retained for the same source account.</summary>
public enum ActivityRegisterClassification
{
    /// <summary>No retained observation has this source transaction id.</summary>
    New,
    /// <summary>The retained observation has identical economic content; retaining adds nothing.</summary>
    Unchanged,
    /// <summary>A higher source revision with different content: a correction of the retained observation.</summary>
    Revision,
    /// <summary>Same transaction id and revision but different content: the source reused an identity.</summary>
    Conflict,
    /// <summary>A lower revision than the one retained, with different content: an outdated observation.</summary>
    Stale,
    /// <summary>
    /// The transaction is retained as cancelled and this row does not raise its revision. An old file staged
    /// again therefore cannot undo a cancellation.
    /// </summary>
    Cancelled
}

public enum ActivityStageStatus
{
    /// <summary>Every row is retainable.</summary>
    Ready,
    /// <summary>Some rows are rejected or conflicting; the rest are retainable only with explicit consent.</summary>
    ReadyWithExclusions,
    /// <summary>A file-level problem (schema drift, encoding, several accounts, no rows) blocks every row.</summary>
    Blocked
}

/// <summary>
/// One interpreted source row. Quantity is a magnitude (the type states direction), except on a corporate
/// action, where it is the signed change in units held, and
/// <see cref="NetCashAmount"/> is normalized to inflow-positive. <see cref="SourceValues"/> retains
/// the original observation.
/// </summary>
public sealed record StagedActivityRow(
    int RowNumber,
    ActivityRowDisposition Disposition,
    ActivityRegisterClassification? Classification,
    AccountActivityType? ActivityType,
    string? AccountId,
    DateOnly? TradeDate,
    DateOnly? SettlementDate,
    string? InstrumentIdType,
    string? InstrumentId,
    decimal? Quantity,
    decimal? Price,
    decimal? GrossAmount,
    decimal? Fees,
    decimal? NetCashAmount,
    string? Currency,
    string? SourceTransactionId,
    int SourceRevision,
    string? ContentHash,
    string? SupersedesContentHash,
    IReadOnlyList<string> SourceValues)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ActivityJournalPreview? JournalPreview { get; init; }

    /// <summary>Stated corporate-action ratio: every <see cref="SplitFrom"/> units became <see cref="SplitTo"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? SplitFrom { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? SplitTo { get; init; }

    /// <summary>
    /// Signed change in units held: buys and transfers in add; sells and transfers out remove; a corporate
    /// action changes them by its own signed quantity.
    /// </summary>
    [JsonIgnore]
    public decimal? PositionDelta => ActivityType switch
    {
        AccountActivityType.Buy or AccountActivityType.TransferIn => Quantity,
        AccountActivityType.Sell or AccountActivityType.TransferOut => -Quantity,
        AccountActivityType.CorporateAction => Quantity,
        _ => null
    };

    /// <summary>
    /// Whether the row counts in totals, exports and roll-forwards: read without a blocking diagnostic and
    /// not outranked by what the register already holds.
    /// </summary>
    [JsonIgnore]
    public bool IsEffective => Disposition == ActivityRowDisposition.Accepted && !IsOutranked;

    /// <summary>Rows the rejection report carries for the operator to correct at the source.</summary>
    [JsonIgnore]
    public bool IsExcluded => Disposition is ActivityRowDisposition.Rejected or ActivityRowDisposition.Duplicate || IsOutranked;

    private bool IsOutranked
        => Classification is ActivityRegisterClassification.Conflict or ActivityRegisterClassification.Stale or ActivityRegisterClassification.Cancelled;

    /// <summary>
    /// Whether retaining this row appends an observation: a new transaction, a correction, or an
    /// unchanged observation under a higher source revision (which advances the revision high-water mark).
    /// </summary>
    [JsonIgnore]
    public bool IsRetainable => Disposition == ActivityRowDisposition.Accepted
        && (Classification is ActivityRegisterClassification.New or ActivityRegisterClassification.Revision
            || Classification == ActivityRegisterClassification.Unchanged && SupersedesContentHash is not null);
}

/// <summary>Native-currency activity totals. Unknown fees are counted, never summed as zero.</summary>
public sealed record ActivityCurrencyTotals(
    string Currency,
    int CashRows,
    decimal Inflows,
    decimal Outflows,
    decimal NetCash,
    decimal KnownFees,
    int UnknownFeeRows);

public sealed record ActivityInstrumentTotal(string InstrumentKey, decimal QuantityIn, decimal QuantityOut, decimal NetQuantity);

public sealed record ActivityControlTotals(
    int Rows,
    IReadOnlyDictionary<string, int> RowsByType,
    IReadOnlyList<ActivityCurrencyTotals> Currencies,
    IReadOnlyList<ActivityInstrumentTotal> Instruments);

/// <summary>
/// A read-only, retained preview of one activity file interpreted through one profile revision and
/// classified against the account's register as it stood at <see cref="RegisterHeadHash"/>.
/// Staging never changes the register, accounts or the ledger.
/// </summary>
public sealed record AccountActivityStage(
    string StageId,
    string StageHash,
    string TenantId,
    string CompanyId,
    string SchemaId,
    int SchemaVersion,
    string ProfileId,
    int ProfileRevision,
    string ProfileHash,
    string SourceSystem,
    string SourceFileName,
    string SourceContentHash,
    long SourceBytes,
    string? AccountId,
    DateOnly? FirstTradeDate,
    DateOnly? LastTradeDate,
    string RegisterHeadHash,
    int RegisterEntries,
    string StagedBy,
    DateTimeOffset StagedAtUtc,
    ActivityStageStatus Status,
    string HistoryClaim,
    IReadOnlyList<string> SourceHeaders,
    IReadOnlyList<string> UnmappedColumns,
    IReadOnlyList<StagedActivityRow> Rows,
    IReadOnlyList<HoldingsDiagnostic> Diagnostics,
    IReadOnlyDictionary<string, int> Classifications,
    ActivityControlTotals ControlTotals)
{
    /// <summary>Content hash of this retained record (computed with this field null).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EvidenceHash { get; init; }

    /// <summary>
    /// Retained transactions dated inside this file's own trade-date range that the file does not list. The
    /// source may have cancelled them, or the file may be a filtered export; nothing is concluded from absence.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<RetainedActivityNotInFile>? NotInFile { get; init; }
}

/// <summary>A retained transaction, as last observed, that a later file covering its date does not list.</summary>
public sealed record RetainedActivityNotInFile(
    string SourceTransactionId,
    int SourceRevision,
    string ContentHash,
    AccountActivityType ActivityType,
    DateOnly TradeDate,
    string? InstrumentIdType,
    string? InstrumentId,
    decimal? Quantity,
    decimal? NetCashAmount,
    string Currency);

public sealed record AccountActivityRetainRequest(string ExpectedStageHash, bool RetainWithExclusions = false)
{
    /// <summary>
    /// Transactions from the stage's <see cref="AccountActivityStage.NotInFile"/> list the operator confirms the
    /// source cancelled. Nothing is cancelled unless it is named here.
    /// </summary>
    public IReadOnlyList<string>? CancelTransactionIds { get; init; }

    /// <summary>Why the named transactions are cancelled. Required with <see cref="CancelTransactionIds"/>.</summary>
    public string? CancellationReason { get; init; }
}

/// <summary>An operator's record that the source no longer reports a transaction.</summary>
public sealed record ActivityCancellation(string Reason);

/// <summary>
/// One retained source observation. Entries are append-only and hash-chained; a revision is a new
/// entry that names the content it supersedes, so every original observation remains readable.
/// </summary>
public sealed record AccountActivityRegisterEntry(
    int Sequence,
    string SourceTransactionId,
    int SourceRevision,
    string ContentHash,
    string? SupersedesContentHash,
    StagedActivityRow Row,
    string StageId,
    string StageHash,
    string ProfileId,
    int ProfileRevision,
    string SourceContentHash,
    string RetainedBy,
    DateTimeOffset RetainedAtUtc,
    string PreviousEntryHash,
    string EntryHash)
{
    /// <summary>
    /// Set when this entry cancels the transaction. <see cref="Row"/> then repeats the observation being
    /// cancelled, and the original entry stays in the register.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ActivityCancellation? Cancellation { get; init; }
}

public sealed record AccountActivityRetentionReceipt(
    string StageId,
    string StageHash,
    string SourceSystem,
    string AccountId,
    bool AlreadyRetained,
    int NewTransactions,
    int Revisions,
    int Unchanged,
    int Excluded,
    string PreviousHeadHash,
    string HeadHash,
    int RegisterEntries,
    string RetainedBy,
    DateTimeOffset RetainedAtUtc)
{
    /// <summary>
    /// Entries appended only to record a higher source revision of unchanged content. They are neither
    /// new transactions nor corrections: no economic field changed.
    /// </summary>
    public int AcknowledgedRevisions { get; init; }

    /// <summary>Retained transactions this stage recorded as cancelled by the source.</summary>
    public int Cancelled { get; init; }
}

public enum RollForwardLineStatus { Matched, Break, NotComparable }

public sealed record RollForwardInstrumentLine(
    string InstrumentKey,
    decimal Opening,
    decimal ActivityDelta,
    decimal ExpectedClosing,
    decimal? ActualClosing,
    decimal? Difference,
    RollForwardLineStatus Status)
{
    /// <summary>The source identifiers behind this line; set when instruments are matched through the Security Master.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? SourceKeys { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; init; }
}

/// <summary>
/// A corporate action's stated change in units compared with its stated ratio applied to the units the
/// supplied evidence says were held before that date.
/// </summary>
public sealed record RollForwardCorporateActionLine(
    string InstrumentKey,
    string SourceTransactionId,
    DateOnly TradeDate,
    decimal UnitsBefore,
    decimal SplitFrom,
    decimal SplitTo,
    decimal StatedChange,
    decimal? RatioChange,
    RollForwardLineStatus Status,
    string? Note);

public sealed record RollForwardCashLine(
    string Currency,
    decimal? Opening,
    decimal ActivityNet,
    int ActivityRows,
    decimal? ExpectedClosing,
    decimal? ActualClosing,
    decimal? Difference,
    RollForwardLineStatus Status,
    string? Note);

/// <summary>
/// Opening holdings + supplied activity = expected closing holdings, compared with an independent
/// closing snapshot per instrument and per native currency at zero tolerance. Differences are
/// reported, never adjusted, and a reconciled roll-forward proves only that the supplied activity
/// explains the change between two observations.
/// </summary>
public sealed record AccountActivityRollForwardReport(
    string OpeningLabel,
    string ActivityLabel,
    string ClosingLabel,
    string AccountId,
    DateOnly OpeningAsOf,
    DateOnly ClosingAsOf,
    ActivityCashDateBasis CashDateBasis,
    HoldingsReconciliationStatus Status,
    int ActivityRowsInWindow,
    int ActivityRowsOutsideWindow,
    IReadOnlyList<RollForwardInstrumentLine> Instruments,
    IReadOnlyList<RollForwardCashLine> Cash,
    IReadOnlyList<string> Notes,
    string HistoryClaim)
{
    public ExchangeIdentityBasis IdentityBasis { get; init; }

    /// <summary>How each source identifier was matched; empty when identifiers are compared as written.</summary>
    public IReadOnlyList<ExchangeIdentityLine> Identities { get; init; } = [];

    /// <summary>Corporate actions in the window that state a ratio.</summary>
    public IReadOnlyList<RollForwardCorporateActionLine> CorporateActions { get; init; } = [];
}
