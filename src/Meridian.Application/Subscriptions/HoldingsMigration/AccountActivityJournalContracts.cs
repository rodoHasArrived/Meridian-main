using Meridian.Contracts.Ledger;

namespace Meridian.Application.Subscriptions.HoldingsMigration;

/// <summary>
/// The accounting roles an activity journal uses. The operator maps each one to a chart path of the
/// target book; that mapping is the accounting policy. Mapping <see cref="TradingCosts"/> to the
/// securities account capitalises commissions, mapping it to an expense account expenses them.
/// A role with no mapping rejects the journals that need it.
/// </summary>
public static class AccountActivityJournalAccounts
{
    public const string Cash = "cash";
    public const string Securities = "securities";
    /// <summary>
    /// Holds sale proceeds until the sold lots are relieved. The activity contract carries no cost, so
    /// a sale is never credited straight to the securities account or to a gain.
    /// </summary>
    public const string SaleProceedsClearing = "sale-proceeds-clearing";
    public const string TradingCosts = "trading-costs";
    public const string LoanPrincipal = "loan-principal";
    public const string AccruedInterest = "accrued-interest";
    public const string DividendIncome = "dividend-income";
    public const string InterestIncome = "interest-income";
    public const string IncomeCharges = "income-charges";
    public const string WithholdingTax = "withholding-tax";
    public const string AccountFees = "account-fees";
    public const string Contributions = "contributions";
    public const string Withdrawals = "withdrawals";

    public static readonly IReadOnlyList<string> All =
    [
        Cash, Securities, SaleProceedsClearing, TradingCosts, LoanPrincipal, AccruedInterest, DividendIncome,
        InterestIncome, IncomeCharges, WithholdingTax, AccountFees, Contributions, Withdrawals
    ];
}

/// <summary>
/// Turns the retained activity of one source account into journal drafts for one ledger book.
/// Nothing here is inferred: the caller states the book, entity, basis, accounting date and accounts.
/// </summary>
public sealed record AccountActivityJournalRequest(
    string SourceSystem,
    string AccountId,
    string FundProfileId,
    Guid LedgerBookId,
    string EntityId,
    AccountingBasisKindDto AccountingBasis,
    ActivityCashDateBasis? DateBasis,
    IReadOnlyDictionary<string, string> AccountPaths,
    DateOnly? From = null,
    DateOnly? To = null,
    ExchangeIdentityBasis IdentityBasis = ExchangeIdentityBasis.SecurityMasterAsOf);

/// <summary>
/// Creates the drafts of a reviewed preview. Held, invalid and corrected transactions stay out;
/// <see cref="AcceptExclusions"/> states that the operator has seen them.
/// </summary>
public sealed record AccountActivityJournalAcceptRequest(
    AccountActivityJournalRequest Preview, string ExpectedFingerprint, bool AcceptExclusions = false);

public enum ActivityJournalState
{
    /// <summary>Accepting the preview creates a draft.</summary>
    New,
    /// <summary>A retained draft already carries this transaction with the same content.</summary>
    AlreadyDrafted,
    /// <summary>A retained draft carries this transaction with different content. It is never overwritten.</summary>
    Correction,
    /// <summary>The journal failed mapping, balance or workbench validation.</summary>
    Invalid,
    /// <summary>The transaction cannot become a journal from the evidence it carries.</summary>
    Held
}

public sealed record ActivityJournalRow(
    string SourceTransactionId,
    int SourceRevision,
    AccountActivityType ActivityType,
    DateOnly TradeDate,
    DateOnly? AccountingDate,
    string Currency,
    decimal? NetCashAmount,
    string? InstrumentIdType,
    string? InstrumentId,
    Guid? SecurityId,
    Guid? CorporateActionId,
    ActivityJournalState State,
    IReadOnlyList<ActivityJournalFinding> Findings);

public sealed record ActivityJournalFinding(string Code, string Message);

/// <summary>
/// Net cash (inflow-positive) of one currency at each stage. Cash of drafted journals is read back from
/// the journals' own cash lines, not from the activity they came from, so a conversion error shows here.
/// </summary>
public sealed record ActivityJournalCurrencyControl(
    string Currency,
    decimal Effective,
    decimal OutsideWindow,
    decimal Held,
    decimal New,
    decimal AlreadyDrafted,
    decimal Correction,
    decimal Invalid)
{
    public decimal Unaccounted => Effective - OutsideWindow - Held - New - AlreadyDrafted - Correction - Invalid;
}

/// <summary>
/// Stage-by-stage account of every retained observation:
/// <c>Observations = Superseded + Cancelled + OutsideWindow + Held + New + AlreadyDrafted + Correction + Invalid + Unaccounted</c>.
/// Drafts are created only when nothing is unaccounted, in count and in each currency's cash.
/// </summary>
public sealed record ActivityJournalControl(
    int Observations,
    int Superseded,
    int Cancelled,
    int OutsideWindow,
    int Held,
    int New,
    int AlreadyDrafted,
    int Correction,
    int Invalid,
    IReadOnlyList<ActivityJournalCurrencyControl> Currencies)
{
    public int Unaccounted => Observations - Superseded - Cancelled - OutsideWindow - Held - New - AlreadyDrafted - Correction - Invalid;

    public bool IsBalanced => Unaccounted == 0 && Currencies.All(currency => currency.Unaccounted == 0m);

    /// <summary>Transactions in the window that accepting leaves out of the ledger.</summary>
    public int Excluded => Held + Correction + Invalid;
}

/// <summary>A draft made from a transaction that the source has since cancelled, or that is now held.</summary>
public sealed record ActivityJournalDraftToReview(string SourceTransactionId, Guid JournalEntryId, string DraftStatus, string Reason);

public sealed record AccountActivityJournalPreview(
    string Fingerprint,
    string SourceSystem,
    string AccountId,
    string RegisterHeadHash,
    ActivityJournalControl Control,
    IReadOnlyList<ActivityJournalRow> Rows,
    IReadOnlyList<ActivityJournalDraftToReview> DraftsToReview,
    IReadOnlyList<string> UnmappedAccounts,
    IReadOnlyList<ExchangeIdentityLine> Identities,
    IReadOnlyList<JournalFileImportJournalDto> Journals,
    string ExclusionsCsv);

public sealed record AccountActivityJournalReceipt(
    string Fingerprint,
    string RegisterHeadHash,
    ActivityJournalControl Control,
    JournalFileImportReceiptDto Drafts);
