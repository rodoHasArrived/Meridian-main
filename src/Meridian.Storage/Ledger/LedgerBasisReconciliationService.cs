using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;

namespace Meridian.Storage.Ledger;

/// <summary>
/// Reconciles two retained ledger books of one reporting entity for an operator who owns both.
/// Read-only: it reads retained books, periods and journals and never posts or restates.
/// </summary>
public sealed class LedgerBasisReconciliationService(ILedgerJournalStore journals, IFundProfileTenancyRegistry tenancy)
{
    public async Task<LedgerBasisReconciliationDto> GetAsync(
        string tenantId,
        string companyId,
        Guid primaryBookId,
        Guid comparisonBookId,
        DateTimeOffset asOf,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(companyId))
            throw new UnauthorizedAccessException("An exact tenant and company are required.");
        if (primaryBookId == Guid.Empty || comparisonBookId == Guid.Empty)
            throw new ArgumentException("Both ledger book identities are required.");
        if (primaryBookId == comparisonBookId)
            throw new ArgumentException("A basis reconciliation compares two different ledger books.");
        if (asOf > DateTimeOffset.UtcNow.AddSeconds(1))
            throw new ArgumentException("The reconciliation cutoff cannot be in the future.");

        var primary = await LoadOwnedBookAsync(tenantId, companyId, primaryBookId, ct).ConfigureAwait(false);
        var comparison = await LoadOwnedBookAsync(tenantId, companyId, comparisonBookId, ct).ConfigureAwait(false);

        // The books' own declarations settle whether an event only one of them carries is a missing
        // posting or outside the other basis. A store that keeps none leaves that question open.
        var declarations = journals is ILedgerBookEventRecognitionStore and ILedgerBookIdentityHistory
            ? await LedgerEconomicEventCoverageService.LoadRequirementsAsync(journals, [primary, comparison], ct).ConfigureAwait(false)
            : null;

        // Bracket the read: a concurrent append, period change or book revision between the two
        // reads means there is no single source population to reconcile.
        var first = await ReadAsync(primary, comparison, asOf, ct).ConfigureAwait(false);
        var second = await ReadAsync(primary, comparison, asOf, ct).ConfigureAwait(false);
        var afterPrimary = await journals.GetLedgerBookAsync(primaryBookId, ct).ConfigureAwait(false);
        var afterComparison = await journals.GetLedgerBookAsync(comparisonBookId, ct).ConfigureAwait(false);
        if (Fingerprint(first) != Fingerprint(second) || afterPrimary != primary || afterComparison != comparison)
        {
            return new LedgerBasisReconciliationDto(LedgerBasisReconciliationStatusDto.Unavailable,
                "The retained books or their postings changed during reconciliation. Refresh to reconcile one stable source population.",
                asOf, null, Summary(primary), Summary(comparison), [], [], null);
        }

        return LedgerBasisReconciliation.Reconcile(primary, second.Primary, comparison, second.Comparison, asOf, declarations);
    }

    private async Task<LedgerBookRecord> LoadOwnedBookAsync(string tenantId, string companyId, Guid bookId, CancellationToken ct)
    {
        var book = await journals.GetLedgerBookAsync(bookId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("The ledger book is unavailable.");
        if (book.LedgerBookId != bookId)
            throw new UnauthorizedAccessException("The returned ledger book does not match the requested identity.");
        var owner = await tenancy.ResolveAsync(book.FundProfileId, ct).ConfigureAwait(false);
        if (owner is null || owner.FundProfileId != book.FundProfileId || owner.TenantId != tenantId || owner.CompanyId != companyId)
            throw new UnauthorizedAccessException("The retained ledger-book ownership does not match this operator scope.");
        return book;
    }

    private async Task<(IReadOnlyList<LedgerJournalEntryRecord> Primary, IReadOnlyList<LedgerJournalEntryRecord> Comparison)> ReadAsync(
        LedgerBookRecord primary, LedgerBookRecord comparison, DateTimeOffset asOf, CancellationToken ct)
        => (await ReadBookAsync(primary, asOf, ct).ConfigureAwait(false),
            await ReadBookAsync(comparison, asOf, ct).ConfigureAwait(false));

    private async Task<IReadOnlyList<LedgerJournalEntryRecord>> ReadBookAsync(LedgerBookRecord book, DateTimeOffset asOf, CancellationToken ct)
    {
        var periods = await journals.ListPeriodsAsync(ledgerBookId: book.LedgerBookId, ct: ct).ConfigureAwait(false);
        var owned = periods.Where(period => period.LedgerBookId == book.LedgerBookId).Select(period => period.PeriodId).ToHashSet();
        var records = await journals.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: book.LedgerBookId, OccurredTo: asOf), ct)
            .ConfigureAwait(false);
        // A journal is part of a book only through a period that book owns. Anything else is a
        // scope failure in the source, not a posting to reconcile.
        if (records.Any(record => !owned.Contains(record.PeriodId)))
            throw new InvalidDataException("The retained journal population includes a posting outside the requested ledger book.");
        return records.Where(record => record.Entry.Timestamp <= asOf).ToArray();
    }

    private static string Fingerprint((IReadOnlyList<LedgerJournalEntryRecord> Primary, IReadOnlyList<LedgerJournalEntryRecord> Comparison) read)
        => string.Join(',', read.Primary.Select(static record => $"{record.Entry.JournalEntryId:N}:{record.GlobalSequence}").Order(StringComparer.Ordinal))
            + "|" + string.Join(',', read.Comparison.Select(static record => $"{record.Entry.JournalEntryId:N}:{record.GlobalSequence}").Order(StringComparer.Ordinal));

    private static LedgerBasisReconciliationBookDto Summary(LedgerBookRecord book)
        => new(book.LedgerBookId, book.DisplayName, book.AccountingBasis, book.AccountingPolicyId,
            book.AccountingPolicyVersion, book.BaseCurrency, 0, []);
}
