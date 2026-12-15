using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;

namespace Meridian.Storage.Ledger;

/// <summary>
/// Reports economic-event coverage across every retained ledger book of one reporting entity for an
/// operator who owns it. Read-only: it reads retained books, periods and journals and never posts.
/// </summary>
public sealed class LedgerEconomicEventCoverageService(ILedgerJournalStore journals, IFundProfileTenancyRegistry tenancy)
{
    public async Task<LedgerEconomicEventCoverageDto> GetAsync(
        string tenantId,
        string companyId,
        string fundProfileId,
        Guid fundStructureNodeId,
        DateTimeOffset asOf,
        IReadOnlyCollection<Guid>? requiredBookIds = null,
        CancellationToken ct = default,
        LedgerEconomicEventRequirementSourceDto requirementSource = LedgerEconomicEventRequirementSourceDto.Caller)
    {
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(companyId))
            throw new UnauthorizedAccessException("An exact tenant and company are required.");
        if (string.IsNullOrWhiteSpace(fundProfileId))
            throw new ArgumentException("A fund profile is required.", nameof(fundProfileId));
        if (fundStructureNodeId == Guid.Empty)
            throw new ArgumentException("A fund-structure node is required.", nameof(fundStructureNodeId));
        if (asOf > DateTimeOffset.UtcNow.AddSeconds(1))
            throw new ArgumentException("The coverage cutoff cannot be in the future.");

        var profile = fundProfileId.Trim();
        var owner = await tenancy.ResolveAsync(profile, ct).ConfigureAwait(false);
        if (owner is null || owner.FundProfileId != profile || owner.TenantId != tenantId || owner.CompanyId != companyId)
            throw new UnauthorizedAccessException("The retained fund-profile ownership does not match this operator scope.");

        var listed = await LoadBooksAsync(profile, fundStructureNodeId, ct).ConfigureAwait(false);
        // Dedicated consolidation books share the node but hold eliminations, not a basis
        // representation of the entity; they are named in the result and left out of coverage.
        var books = listed.Where(static book => !LedgerEconomicEventCoverage.IsConsolidationBook(book)).ToArray();
        var consolidation = listed.Where(LedgerEconomicEventCoverage.IsConsolidationBook)
            .Select(static book => book.LedgerBookId).ToArray();
        if (books.Length == 0)
            throw new KeyNotFoundException("The reporting entity has no retained ledger books.");
        var required = requiredBookIds ?? [];
        if (!Enum.IsDefined(requirementSource))
            throw new ArgumentException("The requirement source is not supported.", nameof(requirementSource));
        var policyRequirements = requirementSource == LedgerEconomicEventRequirementSourceDto.Policy
            ? await LoadRequirementsAsync(journals, books, ct).ConfigureAwait(false)
            : null;

        // Bracket the read: a concurrent append, period change or book revision between the two
        // reads means there is no single source population to report on.
        var first = await ReadAsync(books, asOf, ct).ConfigureAwait(false);
        var second = await ReadAsync(books, asOf, ct).ConfigureAwait(false);
        var after = await LoadBooksAsync(profile, fundStructureNodeId, ct).ConfigureAwait(false);
        if (Fingerprint(first) != Fingerprint(second) || !after.SequenceEqual(listed))
        {
            // Still refuse an unknown required book, so a bad request is not reported as a transient
            // race, and keep the book summaries so the caller can see which entity was read.
            var summary = LedgerEconomicEventCoverage.Evaluate(profile, fundStructureNodeId,
                books.Select(static book => (book, (IReadOnlyList<LedgerJournalEntryRecord>)[])).ToArray(), required, asOf,
                consolidation, policyRequirements);
            return summary with
            {
                Status = LedgerEconomicEventCoverageStatusDto.Unavailable,
                Reason = "The retained books or their postings changed while coverage was read. Refresh to read one stable source population.",
                Events = [],
                ContentHash = null
            };
        }

        return LedgerEconomicEventCoverage.Evaluate(profile, fundStructureNodeId, second, required, asOf, consolidation,
            policyRequirements);
    }

    /// <summary>
    /// Each book's retained identity revisions and event-recognition declarations, from which coverage
    /// decides which books must post each event.
    /// </summary>
    internal static async Task<LedgerEventRecognitionRequirements> LoadRequirementsAsync(
        ILedgerJournalStore journals, IReadOnlyList<LedgerBookRecord> books, CancellationToken ct)
    {
        if (journals is not ILedgerBookEventRecognitionStore declarations || journals is not ILedgerBookIdentityHistory history)
            throw new InvalidOperationException("Declared event-recognition requirements need the authoritative posted ledger.");
        var evidence = new List<(Guid, IReadOnlyList<LedgerBookIdentityRevisionRecord>, IReadOnlyList<LedgerBookEventRecognitionDeclarationRecord>)>();
        foreach (var book in books)
        {
            evidence.Add((book.LedgerBookId,
                await history.ListLedgerBookIdentityRevisionsAsync(book.LedgerBookId, ct).ConfigureAwait(false),
                await declarations.ListEventRecognitionDeclarationsAsync(book.LedgerBookId, ct).ConfigureAwait(false)));
        }

        return new LedgerEventRecognitionRequirements(evidence);
    }

    /// <summary>
    /// Every retained book of the reporting entity, including consolidation books, checked against the
    /// requested scope. Callers that authorize per book check access to all of these before reading.
    /// </summary>
    public async Task<IReadOnlyList<LedgerBookRecord>> ListEntityBooksAsync(string fundProfileId, Guid fundStructureNodeId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(fundProfileId) || fundStructureNodeId == Guid.Empty)
            throw new ArgumentException("A fund profile and fund-structure node are required.");
        return await LoadBooksAsync(fundProfileId.Trim(), fundStructureNodeId, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<LedgerBookRecord>> LoadBooksAsync(string profile, Guid node, CancellationToken ct)
    {
        var listed = await journals.ListLedgerBooksAsync(fundProfileId: profile, fundStructureNodeId: node, ct: ct)
            .ConfigureAwait(false);
        // The store filter is trusted only as far as it is checked: a book of another entity would
        // otherwise be reported as this entity's representation.
        if (listed.Any(book => !string.Equals(book.FundProfileId?.Trim(), profile, StringComparison.Ordinal)
                || book.FundStructureNodeId != node))
        {
            throw new InvalidDataException("The retained ledger-book listing includes a book outside the requested reporting entity.");
        }

        return listed.OrderBy(static book => book.LedgerBookId).ToArray();
    }

    private async Task<IReadOnlyList<(LedgerBookRecord Book, IReadOnlyList<LedgerJournalEntryRecord> Records)>> ReadAsync(
        IReadOnlyList<LedgerBookRecord> books, DateTimeOffset asOf, CancellationToken ct)
    {
        var result = new List<(LedgerBookRecord, IReadOnlyList<LedgerJournalEntryRecord>)>(books.Count);
        foreach (var book in books)
            result.Add((book, await ReadBookAsync(book, asOf, ct).ConfigureAwait(false)));
        return result;
    }

    private async Task<IReadOnlyList<LedgerJournalEntryRecord>> ReadBookAsync(LedgerBookRecord book, DateTimeOffset asOf, CancellationToken ct)
    {
        var periods = await journals.ListPeriodsAsync(ledgerBookId: book.LedgerBookId, ct: ct).ConfigureAwait(false);
        var owned = periods.Where(period => period.LedgerBookId == book.LedgerBookId).Select(period => period.PeriodId).ToHashSet();
        var records = await journals.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: book.LedgerBookId, OccurredTo: asOf), ct)
            .ConfigureAwait(false);
        // A journal is part of a book only through a period that book owns.
        if (records.Any(record => !owned.Contains(record.PeriodId)))
            throw new InvalidDataException("The retained journal population includes a posting outside the requested ledger book.");
        return records.Where(record => record.Entry.Timestamp <= asOf).ToArray();
    }

    private static string Fingerprint(IReadOnlyList<(LedgerBookRecord Book, IReadOnlyList<LedgerJournalEntryRecord> Records)> read)
        => string.Join('|', read.Select(static side =>
            $"{side.Book.LedgerBookId:N}=" + string.Join(',', side.Records
                .Select(static record => $"{record.Entry.JournalEntryId:N}:{record.GlobalSequence}")
                .Order(StringComparer.Ordinal))));
}
