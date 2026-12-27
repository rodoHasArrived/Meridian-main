using System.Globalization;

namespace Meridian.Storage.Ledger;

/// <summary>
/// One row per ledger account with its debits, credits and net for the exported period, computed from
/// the same frozen journal lines as the general ledger. It is period activity, not an opening or
/// closing balance; the trial-balance export carries balances.
/// </summary>
internal static class GeneralLedgerAccountSummaryBuilder
{
    public const string SchemaVersion = "account-summary.v1";

    public static readonly IReadOnlyList<string> Columns =
    [
        "SchemaVersion", "LedgerBookId", "PeriodId", "AccountName", "AccountType", "FinancialAccountId", "Symbol",
        "FunctionalCurrency", "PeriodDebit", "PeriodCredit", "PeriodNetDebit", "JournalCount", "LineCount"
    ];

    public static readonly IReadOnlySet<string> DecimalColumns = new HashSet<string>(StringComparer.Ordinal) { "PeriodDebit", "PeriodCredit", "PeriodNetDebit" };

    public static IReadOnlyList<IReadOnlyList<string>> Build(LedgerBookRecord book, LedgerReportingSnapshot snapshot)
        => snapshot.Journals.SelectMany(record => record.Entry.Lines.Select(line => (record.Entry.JournalEntryId, Line: line)))
            .GroupBy(item => (item.Line.Account.Name, Type: item.Line.Account.AccountType.ToString(),
                FinancialAccountId: item.Line.Account.FinancialAccountId ?? "", Symbol: item.Line.Account.Symbol ?? ""))
            .OrderBy(group => group.Key.Name, StringComparer.Ordinal).ThenBy(group => group.Key.Type, StringComparer.Ordinal)
            .ThenBy(group => group.Key.FinancialAccountId, StringComparer.Ordinal).ThenBy(group => group.Key.Symbol, StringComparer.Ordinal)
            .Select(group =>
            {
                var debit = group.Sum(item => item.Line.Debit);
                var credit = group.Sum(item => item.Line.Credit);
                static string Text(decimal value) => value.ToString(CultureInfo.InvariantCulture);
                return (IReadOnlyList<string>)
                [
                    SchemaVersion, book.LedgerBookId.ToString("D"), snapshot.Period!.PeriodId.ToString("D"), group.Key.Name, group.Key.Type,
                    group.Key.FinancialAccountId, group.Key.Symbol, book.BaseCurrency, Text(debit), Text(credit), Text(debit - credit),
                    group.Select(item => item.JournalEntryId).Distinct().Count().ToString(CultureInfo.InvariantCulture),
                    group.Count().ToString(CultureInfo.InvariantCulture)
                ];
            }).ToArray();
}
