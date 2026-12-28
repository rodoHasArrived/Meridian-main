using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.AccountingSystem;

namespace Meridian.DataIntegration.AccountingSystem.QuickBooks;

public sealed partial class QuickBooksOnlineHttpClient
{
    private sealed record Posting(string Id, string Type, DateOnly Date, string Description,
        AccountingSystemJournalLineDto Line);

    private async Task<IReadOnlyList<AccountingSystemJournalEntryDto>> ReadGeneralLedgerAsync(
        QuickBooksOnlineConnection connection, string token,
        IReadOnlyDictionary<string, AccountingSystemChartAccountDto> chart,
        IReadOnlyList<AccountingSystemJournalEntryDto> manual, string currency, DateOnly start, DateOnly end,
        CancellationToken ct)
    {
        using var document = await GetJsonAsync(BuildReportUri(connection, "GeneralLedger", start, end), token, ct).ConfigureAwait(false);
        var report = document.RootElement;
        if (RequireReportHeader(report, "GeneralLedger", start, end) != currency)
            throw new InvalidOperationException("QuickBooks ledger and trial balance currencies disagree.");
        var columns = ReadReportColumns(report, required: true, ledger: true);
        var rows = ReportRows(report, columns, requireTotals: true);
        var postings = new List<Posting>(rows.Count);
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            string? Value(int index) => index < 0 ? null : ReadString(row.Cells[index], "value")?.Trim();
            var type = Value(columns.Type);
            var id = ReadString(row.Cells[columns.Type], "id")?.Trim();
            if (string.IsNullOrWhiteSpace(type) || string.IsNullOrWhiteSpace(id) ||
                !DateOnly.TryParseExact(Value(columns.Date), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
                date < start || date > end || !chart.TryGetValue(row.AccountId, out var account) ||
                !string.IsNullOrWhiteSpace(account.Currency) && account.Currency != currency)
                throw new InvalidOperationException("QuickBooks ledger activity has an unresolved transaction, date, currency or account.");

            var dimensions = new SortedDictionary<string, string>(StringComparer.Ordinal);
            void Dimension(string key, int index)
            {
                if (index < 0)
                    return;
                var reference = ReadString(row.Cells[index], "id");
                if (!string.IsNullOrWhiteSpace(reference))
                    dimensions.Add(key, reference);
                else if (!string.IsNullOrWhiteSpace(Value(index)))
                    throw new InvalidOperationException("QuickBooks ledger dimensions must include stable identifiers.");
            }
            Dimension("class", columns.Class);
            Dimension("department", columns.Department);
            var evidence = $"quickbooks:company:{connection.RealmId}:general-ledger:{id}";
            var lineId = (postings.Count + 1).ToString(CultureInfo.InvariantCulture);
            var memo = FirstNonBlank(Value(columns.Memo), Value(columns.Number), type);
            postings.Add(new(id, type, date, memo,
                new AccountingSystemJournalLineDto(lineId, row.AccountId, account.AccountCode, memo, row.Debit,
                    row.Credit, currency, $"{evidence}:row:{lineId}")
                {
                    ProviderDimensions = dimensions.Count > 0 ? dimensions : null
                }));
        }

        // JournalEntry has useful private notes and line IDs, but omits invoices, bills, payments, etc.
        // Retain each manual journal once, only after proving both sources agree on its entire distribution.
        var byId = manual.ToDictionary(j => j.ExternalJournalEntryId, StringComparer.Ordinal);
        var journals = new List<AccountingSystemJournalEntryDto>();
        foreach (var transaction in postings.GroupBy(p => p.Id, StringComparer.Ordinal))
        {
            var first = transaction.First();
            var lines = transaction.Select(p => p.Line).ToArray();
            var debits = lines.Sum(l => l.Debit);
            var credits = lines.Sum(l => l.Credit);
            if (transaction.Any(p => p.Date != first.Date || p.Type != first.Type) || lines.Length < 2 || debits != credits)
                throw new InvalidOperationException("Each QuickBooks ledger transaction must have one date, one type and balanced postings.");
            if (first.Type is "Journal Entry" or "JournalEntry" or "Journal")
            {
                if (!byId.Remove(first.Id, out var entry) || entry.AccountingDate != first.Date ||
                    !string.IsNullOrWhiteSpace(entry.Currency) && entry.Currency != currency ||
                    !Distribution(entry.Lines).SequenceEqual(Distribution(lines)))
                    throw new InvalidOperationException("A QuickBooks journal disagrees with its general ledger postings.");
                journals.Add(entry with { Currency = currency, Lines = entry.Lines.Select(l => l with { Currency = currency }).ToArray() });
            }
            else
            {
                journals.Add(new($"gl:{first.Id}", first.Date, first.Description, currency, debits, credits, lines,
                    $"quickbooks:company:{connection.RealmId}:general-ledger:{first.Id}:{SanitizeEvidenceId(first.Type)}"));
            }
        }
        if (byId.Count > 0)
            throw new InvalidOperationException("The QuickBooks ledger omitted manual journals from this period.");
        return journals;
    }

    private static IEnumerable<(string Account, decimal Debit, decimal Credit, string? Class, string? Department)> Distribution(
        IEnumerable<AccountingSystemJournalLineDto> lines)
        => lines.Select(line => (line.ExternalAccountId, line.Debit, line.Credit,
                Class: line.ProviderDimensions?.GetValueOrDefault("class"),
                Department: line.ProviderDimensions?.GetValueOrDefault("department")))
            .OrderBy(l => l.ExternalAccountId, StringComparer.Ordinal).ThenBy(l => l.Debit).ThenBy(l => l.Credit)
            .ThenBy(l => l.Class, StringComparer.Ordinal).ThenBy(l => l.Department, StringComparer.Ordinal);
}
