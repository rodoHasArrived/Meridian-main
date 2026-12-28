using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Banking;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class LedgerEndpoints
{
    /// <summary>One explicitly chosen principal account, inception through the lender observation date.</summary>
    internal static async Task<IResult> CompareLiabilityAsync(HttpContext context, ExternalLiabilityObservationDto observation,
        Guid bookId, string account, string? financialAccountId, JsonSerializerOptions options, CancellationToken ct)
    {
        if (!HasLedgerReadPermission(context))
            return EndpointHelpers.Forbidden();
        if (bookId == Guid.Empty || string.IsNullOrWhiteSpace(account) || account.Length > 256 || financialAccountId?.Length > 256)
            return Results.BadRequest(new { error = "Select the ledger book and dedicated principal account." });
        if (ResolveJournalStore(context) is not { } store || context.RequestServices.GetService<ILedgerBookService>() is null)
            return ServiceUnavailable();
        var book = await ResolveAccessiblePreparationBookAsync(context, bookId).ConfigureAwait(false);
        if (book is null || book.FundProfileId != observation.FundProfileId)
            return EndpointHelpers.Forbidden();
        if (!string.Equals(observation.Currency, book.BaseCurrency, StringComparison.OrdinalIgnoreCase))
            return Results.Problem("Select a ledger book in the facility currency. No conversion is applied.", statusCode: 422);

        var journals = await store.QueryAsync(new LedgerJournalEntryQuery(
            LedgerBookId: bookId, AccountName: account.Trim()), ct).ConfigureAwait(false);
        foreach (var id in journals.Select(r => r.PeriodId).Distinct())
        {
            var period = await store.GetPeriodAsync(id, ct).ConfigureAwait(false);
            if (period is null || period.PeriodId != id || period.LedgerBookId != bookId)
                return EndpointHelpers.Forbidden();
        }
        var comparison = ComparePrincipal(observation, bookId, book.AccountingBasis, account.Trim(),
            string.IsNullOrWhiteSpace(financialAccountId) ? null : financialAccountId.Trim(), journals);
        return comparison is null
            ? Results.Problem("The selected account has ambiguous identities, dimensions, currencies or amounts outside exact precision. Verify the ledger mapping.", statusCode: 422)
            : Results.Json(comparison, options);
    }

    internal static TreasuryLedgerComparison? ComparePrincipal(ExternalLiabilityObservationDto observed,
        Guid bookId, AccountingBasisKindDto basis, string account, string? financialAccountId,
        IReadOnlyList<LedgerJournalEntryRecord> journals)
    {
        static string? Amount(decimal? amount) => amount?.ToString(CultureInfo.InvariantCulture);
        var lines = new List<TreasuryLedgerLine>();
        var journalIds = new HashSet<Guid>();
        var lineIds = new HashSet<Guid>();
        var entries = new List<decimal>();
        string? dimensions = null;
        string? chart = null;
        foreach (var record in journals.OrderBy(r => r.GlobalSequence))
        {
            var journal = record.Entry;
            var effective = journal.Metadata.EffectiveDate ?? DateOnly.FromDateTime(journal.Timestamp.UtcDateTime);
            if (effective > observed.AsOfDate)
                continue;
            if (journal.JournalEntryId == Guid.Empty || record.PeriodId == Guid.Empty || !journalIds.Add(journal.JournalEntryId))
                return null;
            foreach (var line in journal.Lines.Where(l => l.Account.Name == account &&
                string.Equals(l.Account.FinancialAccountId, financialAccountId, StringComparison.OrdinalIgnoreCase)))
            {
                var scope = ResolveLineDimensions(record, line);
                var signature = TrialBalanceDimensionSignature(scope, observed.FundProfileId);
                if (record.AccountingBasis != basis || (line.ChartAccount is not null && string.IsNullOrWhiteSpace(line.ChartAccount.NodeId))
                    || (lines.Count > 0 && chart != line.ChartAccount?.NodeId)
                    || line.Account.AccountType != LedgerAccountType.Liability || line.Account.Symbol is not null ||
                    line.Account.SecurityId.HasValue || line.EntryId == Guid.Empty || !lineIds.Add(line.EntryId) ||
                    line.JournalEntryId != journal.JournalEntryId || scope?.FundId is { } fund && fund != observed.FundProfileId ||
                    scope?.BookId is { } book && book != bookId.ToString("D") ||
                    dimensions is not null && signature != dimensions ||
                    line.Currency is { } currency && !string.Equals(currency.FunctionalCurrency, observed.Currency, StringComparison.OrdinalIgnoreCase))
                    return null;
                chart = line.ChartAccount?.NodeId;
                dimensions = signature;
                entries.Add(line.Credit);
                entries.Add(-line.Debit);
                lines.Add(new(record.PeriodId, journal.JournalEntryId, line.EntryId, effective,
                    Amount(line.Debit)!, Amount(line.Credit)!));
            }
        }
        var posted = TreasuryAmount.SumExact(entries);
        var difference = observed.PrincipalOutstanding is { } principal && posted is { } amount
            ? TreasuryAmount.SumExact([principal, -amount]) : null;
        if (lines.Count > 0 && (posted is null || observed.PrincipalOutstanding.HasValue && difference is null))
            return null;
        return new(observed.ObservationId, bookId, account, financialAccountId, basis.ToString(), observed.Currency,
            observed.AsOfDate, Amount(observed.PrincipalOutstanding), Amount(posted),
            Amount(difference), lines);
    }
}
