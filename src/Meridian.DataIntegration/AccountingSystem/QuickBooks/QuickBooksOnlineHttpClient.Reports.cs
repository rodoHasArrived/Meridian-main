using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.DataIntegration.AccountingSystem.QuickBooks;

public sealed partial class QuickBooksOnlineHttpClient
{
    private sealed record ReportColumns(int Count, int Debit, int Credit, int Account,
        int Date = -1, int Type = -1, int Memo = -1, int Number = -1, int Class = -1, int Department = -1);

    private sealed record ReportRow(string AccountId, decimal Debit, decimal Credit, JsonElement[] Cells);

    private static string RequireReportHeader(JsonElement report, string name, DateOnly start, DateOnly end)
    {
        static bool Matches(JsonElement header, string field, DateOnly date)
            => DateOnly.TryParseExact(ReadString(header, field), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var value) && date == value;

        static bool Incomplete(JsonElement container) =>
            new[] { "Truncated", "IsTruncated", "HasMore", "IsMoreData", "HasMoreData" }
                .Any(name => TryGetProperty(container, name, out _) && ReadBool(container, name) != false);

        if (!TryGetProperty(report, "Header", out var header) || ReadString(header, "ReportName") != name ||
            !Matches(header, "StartPeriod", start) || !Matches(header, "EndPeriod", end) ||
            !string.Equals(ReadString(header, "ReportBasis"), "Accrual", StringComparison.OrdinalIgnoreCase) ||
            !ProviderCurrencyCodes.TryNormalizeMajorUnit(ReadString(header, "Currency"), out var currency, out _) ||
            currency is null || !Iso4217Currencies.Codes.Contains(currency) || currency is "XXX" or "XTS" ||
            TryGetProperty(report, "Fault", out _) || TryGetProperty(report, "Warnings", out _) ||
            Incomplete(header) || Incomplete(report))
            throw new InvalidOperationException("The QuickBooks report must cover the requested accrual period in a stated reporting currency without truncation.");
        if (TryGetProperty(header, "Option", out var options) && (options.ValueKind != JsonValueKind.Array ||
            options.EnumerateArray().Any(o => ReadString(o, "Name")?.ToLowerInvariant() is "truncated" or "ismoredata" or "hasmore" or "hasmoredata" or "istruncated"
                && ReadBool(o, "Value") != false)))
            throw new InvalidOperationException("The QuickBooks report has incomplete coverage.");
        return currency;
    }

    private static ReportColumns ReadReportColumns(JsonElement report, bool required, bool ledger = false)
    {
        if (!TryGetProperty(report, "Columns", out var wrapper) && !required)
            return new(3, 1, 2, 0); // Headerless, legacy preview only.
        if (!TryGetProperty(wrapper, "Column", out var columns) || columns.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("QuickBooks report columns are missing.");
        var keys = columns.EnumerateArray().Select(col =>
        {
            var keys = TryGetProperty(col, "MetaData", out var metadata) && metadata.ValueKind == JsonValueKind.Array
                ? metadata.EnumerateArray().Where(m => ReadString(m, "Name") == "ColKey").Select(m => ReadString(m, "Value")).ToArray() : [];
            return (keys.SingleOrDefault() ?? ReadString(col, "ColTitle") ?? ReadString(col, "ColType"))?.Trim().ToLowerInvariant();
        }).ToArray();

        int Index(bool requiredColumn, params string[] names)
        {
            var indices = Enumerable.Range(0, keys.Length).Where(i => names.Contains(keys[i])).ToArray();
            if (indices.Length > 1 || indices.Length == 0 && requiredColumn)
                throw new InvalidOperationException("QuickBooks report columns are missing or ambiguous.");
            return indices.SingleOrDefault(-1);
        }

        return new(keys.Length, Index(true, "debt_amt", "debit_amt", "debit", "debits"),
            Index(true, "credit_amt", "credit", "credits"), Index(!ledger, "account", "account_name", "account name"),
            Index(ledger, "tx_date", "txn_date", "date"), Index(ledger, "txn_type", "transaction type"),
            Index(false, "memo", "memo/description"), Index(false, "doc_num", "num"),
            Index(ledger, "klass_name", "class", "class_name"), Index(ledger, "dept_name", "department", "location"));
    }

    private static List<ReportRow> ReportRows(JsonElement report, ReportColumns columns, bool requireTotals)
    {
        var result = new List<ReportRow>();
        var ledger = columns.Type >= 0;
        (decimal Debit, decimal Credit)? total = null;

        JsonElement[] Cells(JsonElement row)
        {
            if (!TryGetProperty(row, "ColData", out var cells) || cells.ValueKind != JsonValueKind.Array ||
                cells.GetArrayLength() != columns.Count || cells.EnumerateArray().Any(c => c.ValueKind != JsonValueKind.Object))
                throw new InvalidOperationException("QuickBooks supplied an incomplete report row.");
            return cells.EnumerateArray().ToArray();
        }

        (decimal Debit, decimal Credit) Amounts(JsonElement[] cells)
            => (ReadBalance(cells[columns.Debit]), ReadBalance(cells[columns.Credit]));

        void GrandTotal(JsonElement summary)
        {
            if (total.HasValue)
                throw new InvalidOperationException("QuickBooks supplied duplicate report totals.");
            total = Amounts(Cells(summary));
        }

        void ReadSection(JsonElement section, string? account)
        {
            if (!TryGetProperty(section, "Rows", out var rows) || !TryGetProperty(rows, "Row", out var values) ||
                values.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("The QuickBooks report has no complete rows collection.");
            foreach (var row in values.EnumerateArray())
            {
                var nested = TryGetProperty(row, "Rows", out _);
                var hasSummary = TryGetProperty(row, "Summary", out var summary);
                if ((nested || hasSummary) && TryGetProperty(row, "ColData", out _))
                    throw new InvalidOperationException("A QuickBooks report row cannot also be a section or total.");
                if (nested)
                {
                    var group = account;
                    if (ledger && TryGetProperty(row, "Header", out var header) &&
                        TryGetProperty(header, "ColData", out var labels) && labels.ValueKind == JsonValueKind.Array &&
                        labels.GetArrayLength() > 0)
                        group = ReadString(labels[0], "id");
                    var first = result.Count;
                    ReadSection(row, group);
                    if (hasSummary && Amounts(Cells(summary)) != (result.Skip(first).Sum(l => l.Debit), result.Skip(first).Sum(l => l.Credit)))
                        throw new InvalidOperationException("QuickBooks report lines disagree with their account subtotal.");
                    continue;
                }
                if (hasSummary && ReadString(row, "group") == "GrandTotal" && !TryGetProperty(row, "ColData", out _))
                {
                    GrandTotal(summary);
                    continue;
                }
                var cells = Cells(row);
                var (debit, credit) = Amounts(cells);
                var id = columns.Account >= 0 ? ReadString(cells[columns.Account], "id") : account;
                if (!ledger && string.IsNullOrWhiteSpace(id) &&
                    string.Equals(ReadString(cells[columns.Account], "value")?.Trim(), "total", StringComparison.OrdinalIgnoreCase))
                {
                    GrandTotal(row);
                    continue;
                }
                if (ledger && debit == 0 && credit == 0 && ReadString(cells[columns.Date], "value") == "Beginning Balance"
                    && string.IsNullOrWhiteSpace(ReadString(cells[columns.Type], "id")))
                    continue;
                if (string.IsNullOrWhiteSpace(id) || columns.Account >= 0 && account is not null && account != id ||
                    debit < 0 || credit < 0 || debit > 0 && credit > 0 || ledger && debit == 0 && credit == 0)
                    throw new InvalidOperationException("QuickBooks report rows require an unambiguous account and valid debit or credit.");
                result.Add(new(id, debit, credit, cells));
            }
        }

        ReadSection(report, null);
        if (requireTotals && (!total.HasValue || total.Value.Debit != total.Value.Credit) ||
            total.HasValue && total != (result.Sum(r => r.Debit), result.Sum(r => r.Credit)))
            throw new InvalidOperationException("QuickBooks must supply complete report totals matching every detail row.");
        return result;
    }
}
