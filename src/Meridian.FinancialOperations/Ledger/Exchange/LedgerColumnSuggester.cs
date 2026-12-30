using System.Text;
using Meridian.Contracts.Ledger;

namespace Meridian.FinancialOperations.Ledger.Exchange;

/// <summary>
/// Names the columns of a ledger file whose headings match a known name for a field. A suggestion is only
/// ever offered to an operator: it is never applied, saved or used to read a file. Headings are compared
/// after ignoring case, spaces and punctuation. A merely similar spelling is not a match.
/// <para>The names leave out what the operator must state. No heading decides the sign convention, and a
/// heading that says which balance it holds, such as closing or year-to-date, is not suggested.</para>
/// </summary>
public static class LedgerColumnSuggester
{
    private static readonly string[] Debit = ["Debit", "Debits", "Debit Amount", "Amount Debit", "Dr", "Journal Entry Line Debit"];
    private static readonly string[] Credit = ["Credit", "Credits", "Credit Amount", "Amount Credit", "Cr", "Journal Entry Line Credit"];
    private static readonly string[] Currency = ["Currency", "Currency Code", "Ccy"];
    private static readonly string[] AccountCode =
        ["Account Code", "Account Number", "Account No", "Acct No", "Acct Number", "GL Account", "GL Code", "Ledger Account", "Nominal Code"];

    // Keyed by the profile's own JSON names.
    private static readonly (string Field, string[] Names)[] Journal =
    [
        ("journalIdColumn", ["Journal", "Journal Number", "Journal No", "Journal Id", "Journal Entry", "Journal Entry Number", "Journal Entry No",
            "Journal Entry Id", "JE Number", "JE No", "JE Id", "Entry Number", "Entry No", "Voucher Number", "Voucher No", "External Id"]),
        ("accountingDateColumn", ["Accounting Date", "Posting Date", "Effective Date", "Journal Date", "GL Date", "Date"]),
        ("accountColumn", ["Account", "Account Name", .. AccountCode, "Journal Entry Line Account"]),
        ("debitColumn", Debit),
        ("creditColumn", Credit),
        ("amountColumn", ["Amount", "Net", "Net Amount", "Signed Amount"]),
        ("currencyColumn", Currency),
        ("journalMemoColumn", ["Journal Memo", "Journal Description", "Header Memo", "Narration"]),
        // A plain memo can differ by line, so it is offered where that is allowed.
        ("lineMemoColumn", ["Line Memo", "Line Description", "Memo", "Description", "Memo Description", "Journal Entry Line Memo"])
    ];

    // Keyed by the meridian.trial-balance v1 field names. A bare "Account" could be a code or a name.
    private static readonly (string Field, string[] Names)[] TrialBalance =
    [
        ("account_code", AccountCode),
        ("account_name", ["Account Name", "Account Description", "Account Title"]),
        ("account_type", ["Account Type", "Type"]),
        ("currency", Currency),
        ("debit", Debit),
        ("credit", Credit),
        ("balance", ["Balance", "Net Balance"]),
        ("as_of_date", ["As Of Date", "As Of", "Balance Date", "Period End", "Period End Date"]),
        ("external_account_id", ["External Account Id", "Account Id"]),
        ("source_record_id", ["Source Record Id", "Record Id"])
    ];

    public static IReadOnlyList<LedgerColumnSuggestionDto> ForJournal(IReadOnlyList<string> columns) => Suggest(columns, Journal);

    public static IReadOnlyList<LedgerColumnSuggestionDto> ForTrialBalance(IReadOnlyList<string> columns) => Suggest(columns, TrialBalance);

    private static LedgerColumnSuggestionDto[] Suggest(IReadOnlyList<string> columns, (string Field, string[] Names)[] fields)
    {
        ArgumentNullException.ThrowIfNull(columns);
        // A heading used twice cannot say which column is meant.
        var headings = columns.GroupBy(column => column.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Key.Length > 0 && group.Count() == 1)
            .Select(group => (Heading: group.Single(), Key: Normalize(group.Key))).ToArray();
        return fields
            .Select(field =>
            {
                var names = field.Names.Select(Normalize).ToHashSet(StringComparer.Ordinal);
                return new LedgerColumnSuggestionDto(field.Field,
                    headings.Where(heading => names.Contains(heading.Key)).Select(heading => heading.Heading).ToArray());
            })
            .Where(suggestion => suggestion.Columns.Count > 0).ToArray();
    }

    private static string Normalize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (character == '#')
                builder.Append("number");
            else if (char.IsLetterOrDigit(character))
                builder.Append(char.ToLowerInvariant(character));
        }
        return builder.ToString();
    }
}
