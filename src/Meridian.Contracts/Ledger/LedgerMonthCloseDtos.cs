using System.Text.Json.Serialization;

namespace Meridian.Contracts.Ledger;

[JsonConverter(typeof(JsonStringEnumConverter<LedgerMonthCloseStatus>))]
public enum LedgerMonthCloseStatus
{
    /// <summary>At least one check is open or could not be read.</summary>
    NeedsWork,

    /// <summary>Every check is settled and the shared close decision allows the lock.</summary>
    ReadyToLock,
    Locked
}

[JsonConverter(typeof(JsonStringEnumConverter<LedgerMonthCloseCheckStatus>))]
public enum LedgerMonthCloseCheckStatus
{
    Done,

    /// <summary>Something is missing or does not agree.</summary>
    Open,

    /// <summary>Nothing is known yet, because the check could not be read or waits for an earlier one. Never the same as done.</summary>
    NotChecked,
    NotNeeded
}

/// <summary>
/// Everything one month of a ledger book still needs before it can be locked. It reads the checks that decide
/// the close and never replaces them.
/// </summary>
/// <param name="Periods">Every accounting period of the book, oldest first.</param>
/// <param name="PeriodId">The period shown, or null when the book has none.</param>
/// <param name="OpenChecks">Checks that are open or not checked.</param>
/// <param name="Accounts">The accounts whose activity belongs in the book, each with its own checks.</param>
/// <param name="BookChecks">Checks of the book as a whole, in the order to finish them.</param>
/// <param name="TrialBalance">Null when the period has no totals that can be read.</param>
/// <param name="CanManage">True when the signed-in user may list expected statements, accept gaps and close the month to posting.</param>
public sealed record LedgerMonthCloseDto(
    Guid LedgerBookId,
    string BookName,
    string FundProfileId,
    string Currency,
    IReadOnlyList<LedgerMonthClosePeriodDto> Periods,
    Guid? PeriodId,
    LedgerMonthCloseStatus Status,
    int OpenChecks,
    IReadOnlyList<LedgerMonthCloseAccountDto> Accounts,
    IReadOnlyList<LedgerMonthCloseCheckDto> BookChecks,
    LedgerMonthCloseTrialBalanceDto? TrialBalance,
    IReadOnlyList<string> Notes,
    bool CanManage = false);

/// <summary>Version is decimal text so browser clients can identify the exact lock even beyond safe integers.</summary>
public sealed record LedgerMonthClosePeriodDto(
    Guid PeriodId, string Label, DateOnly StartDate, DateOnly EndDate, LedgerPeriodStatusDto Status,
    string? Version = null);

public sealed record LedgerMonthCloseAccountDto(
    Guid AccountId, string DisplayName, string? Institution, Guid? EntityId, IReadOnlyList<LedgerMonthCloseCheckDto> Checks);

/// <param name="Key">Names the check, so a page can say where to settle it. One of <see cref="LedgerMonthCloseCheckKeys"/>.</param>
/// <param name="Count">How many items are open; more than <paramref name="Items"/> lists when there are many.</param>
/// <param name="Items">The first open items, in words.</param>
public sealed record LedgerMonthCloseCheckDto(
    string Key, LedgerMonthCloseCheckStatus Status, string Summary, int Count, IReadOnlyList<string> Items);

/// <summary>Total debits and credits posted in the period. Amounts are plain decimal text.</summary>
public sealed record LedgerMonthCloseTrialBalanceDto(string Debits, string Credits, bool Tied);

/// <summary>Lists the statements an account needs for the whole month.</summary>
/// <param name="Datasets">Activity, Positions, Cash, or several of them. One already listed is left as it is.</param>
public sealed record ExpectLedgerMonthStatementsRequest(Guid AccountId, Guid PeriodId, IReadOnlyList<string> Datasets);

public static class LedgerMonthCloseCheckKeys
{
    public const string Account = "account";
    public const string Opening = "opening";
    public const string Statements = "statements";
    public const string Trades = "trades";
    public const string Entries = "entries";
    public const string StatementBalances = "statement-balances";
    public const string Agreement = "agreement";
    public const string EarlierMonth = "earlier-month";
    public const string Journals = "journals";
    public const string TrialBalance = "trial-balance";
    public const string SoftClose = "soft-close";
    public const string SignOffs = "sign-offs";
    public const string Controls = "controls";
}
