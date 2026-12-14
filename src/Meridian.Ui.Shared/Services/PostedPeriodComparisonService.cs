using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Endpoints;

namespace Meridian.Ui.Shared.Services;

/// <summary>Source-backed comparisons of posted accounting periods under retained fund ownership.</summary>
public sealed class PostedPeriodComparisonService(
    ILedgerJournalStore journals, ILedgerBookService books, IFundProfileTenancyRegistry tenancy)
{
    public async Task<PostedPeriodComparisonDto> GetAsync(string tenantId, string companyId,
        Guid bookId, Guid currentPeriodId, Guid? baselinePeriodId, DateTimeOffset asOf,
        LedgerDimensionSetDto? dimensions,
        Func<IReadOnlyList<LedgerJournalEntryRecord>, IReadOnlyList<LedgerJournalEntryDto>> project,
        CancellationToken ct = default, AccountingBasisKindDto? accountingBasis = null,
        PostedComparisonMeasureDto measure = PostedComparisonMeasureDto.Movements,
        string? explainAccountKey = null, string? expectedPopulationHash = null)
    {
        ct.ThrowIfCancellationRequested();
        if ((explainAccountKey is null) != (expectedPopulationHash is null)
            || explainAccountKey is not null && (!Sha256Digest.IsCanonical(explainAccountKey)
                || !Sha256Digest.IsCanonical(expectedPopulationHash!)))
            throw new ArgumentException("An explanation requires both an exact account key and its expected population fingerprint.");
        if (!Enum.IsDefined(measure))
            throw new ArgumentException("The comparison measure is unsupported.");
        var closingBalances = measure == PostedComparisonMeasureDto.ClosingBalances;
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(companyId))
            throw new UnauthorizedAccessException("An exact tenant and company are required.");
        if (asOf > DateTimeOffset.UtcNow.AddSeconds(1))
            throw new ArgumentException("The accounting comparison cutoff cannot be in the future.");
        var book = await books.GetBookAsync(bookId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("The ledger book is unavailable.");
        if (book.LedgerBookId != bookId)
            throw new UnauthorizedAccessException("The returned ledger book does not match the requested source identity.");
        var selectedBasis = accountingBasis ?? book.AccountingBasis;
        if (!Enum.IsDefined(selectedBasis))
            throw new ArgumentException("The selected accounting basis is unsupported.");
        var owner = await tenancy.ResolveAsync(book.FundProfileId, ct).ConfigureAwait(false);
        if (owner is null || owner.FundProfileId != book.FundProfileId || owner.TenantId != tenantId || owner.CompanyId != companyId)
            throw new UnauthorizedAccessException("The retained ledger-book ownership does not match this operator scope.");
        var current = await journals.GetPeriodAsync(currentPeriodId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("The current ledger period is unavailable.");
        if (current.PeriodId != currentPeriodId || current.LedgerBookId != bookId)
            throw new UnauthorizedAccessException("The returned period does not match the requested ledger source identity.");
        var periods = await journals.ListPeriodsAsync(ledgerBookId: bookId, ct: ct).ConfigureAwait(false);
        LedgerAccountingPeriod? baseline;
        if (baselinePeriodId is { } explicitId)
        {
            baseline = await journals.GetPeriodAsync(explicitId, ct).ConfigureAwait(false);
            if (baseline is not null && (baseline.PeriodId != explicitId || baseline.LedgerBookId != bookId))
                throw new UnauthorizedAccessException("The baseline is outside this ledger book.");
        }
        else
        {
            var candidates = periods.Where(period => period.LedgerBookId == bookId && IsCompleted(period)
                && period.EndDate < current.StartDate).OrderByDescending(period => period.EndDate).ToArray();
            if (candidates.Length > 1 && candidates[0].EndDate == candidates[1].EndDate)
                return Result("Unavailable", "The prior fiscal period is ambiguous. Select an exact completed baseline.", null);
            baseline = candidates.FirstOrDefault();
        }
        if (baseline is null)
            return Result("Unavailable", "No completed prior period is available for this ledger book.", null);
        if (!IsCompleted(baseline) || baseline.EndDate >= current.StartDate)
            return Result("Incompatible", "The baseline must be a completed prior fiscal period in the same ledger book.", null);
        // Balances are point-in-time: the baseline is the prior period's full close, never an
        // "equivalent elapsed" slice, which only makes sense for activity.
        var windows = closingBalances ? SelectClosingWindows(current, baseline, asOf) : SelectWindows(current, baseline, asOf);
        if (windows.Reason is not null)
            return Result("Unavailable", windows.Reason, windows.Baseline);
        var currentWindow = windows.Current;
        var baselineWindow = windows.Baseline!;
        var periodEnds = closingBalances
            ? periods.Where(period => period.LedgerBookId == bookId).ToDictionary(period => period.PeriodId, period => period.EndDate)
            : null;
        // Bracket both populations. A concurrent append cannot yield a silently mixed comparison.
        Observation observed;
        try
        {
            var previousFingerprint = (await ReadObservationAsync().ConfigureAwait(false)).Fingerprint;
            observed = await ReadObservationAsync().ConfigureAwait(false);
            if (previousFingerprint != observed.Fingerprint)
            {
                previousFingerprint = observed.Fingerprint;
                observed = await ReadObservationAsync().ConfigureAwait(false);
                if (previousFingerprint != observed.Fingerprint)
                    return Result("Unavailable", "The posted journal population is changing. Refresh to compare one stable source population.", baselineWindow);
            }
        }
        catch (ClosingBalanceUnavailableException exception)
        {
            return Result("Unavailable", exception.Message, baselineWindow);
        }
        var afterCurrent = await journals.GetPeriodAsync(current.PeriodId, ct).ConfigureAwait(false);
        var afterBaseline = await journals.GetPeriodAsync(baseline.PeriodId, ct).ConfigureAwait(false);
        var afterBook = await books.GetBookAsync(bookId, ct).ConfigureAwait(false);
        if (afterCurrent?.Version != current.Version || afterBaseline?.Version != baseline.Version || afterBook != book)
            return Result("Unavailable", "The ledger book or period changed during comparison. Refresh before relying on the result.", baselineWindow);
        // Legacy periods may retain multiple independent accounting bases. Filter source records,
        // before dimensions or aggregation, so one basis can never borrow another's postings.
        var currentBasisRecords = observed.Current.Where(record => record.AccountingBasis == selectedBasis).ToArray();
        var baselineBasisRecords = observed.Baseline.Where(record => record.AccountingBasis == selectedBasis).ToArray();
        if (selectedBasis != book.AccountingBasis && (currentBasisRecords.Length == 0 || baselineBasisRecords.Length == 0))
            return Result("Unavailable", "Retained postings do not establish this non-book accounting basis in both comparison intervals.", baselineWindow);
        // Explanations use the same records as the verified fingerprint. The projection may
        // select and map them, but cannot replace a source record under that fingerprint.
        var currentProjected = project(Array.AsReadOnly(currentBasisRecords));
        var baselineProjected = project(Array.AsReadOnly(baselineBasisRecords));
        if (currentProjected.Concat(baselineProjected).Any(entry => entry.AccountingBasis != selectedBasis))
            throw new InvalidDataException("The projected comparison does not preserve its selected accounting basis.");
        var selectedJournalIds = currentProjected.Concat(baselineProjected).Select(entry => entry.JournalEntryId).ToHashSet();
        var selectedLineIds = currentProjected.Concat(baselineProjected).SelectMany(entry => entry.Lines).Select(line => line.EntryId).ToHashSet();
        var selectedRecords = observed.Current.Concat(observed.Baseline).Where(record => selectedJournalIds.Contains(record.Entry.JournalEntryId)).ToArray();
        if (selectedRecords.Any(record => record.AccountingBasis != selectedBasis
            || record.AccountingPolicyId != book.AccountingPolicyId || record.AccountingPolicyVersion != book.AccountingPolicyVersion))
            return Result("Incompatible", "The retained postings use different accounting bases or policy versions. Their balances are not combined.", baselineWindow);
        if (selectedRecords.SelectMany(record => record.Entry.Lines).Where(line => selectedLineIds.Contains(line.EntryId))
            .Any(line => line.Currency is { } currency && currency.FunctionalCurrency != book.BaseCurrency))
            return Result("Incompatible", "The retained postings do not share the ledger book's functional currency.", baselineWindow);
        var lines = CompareLines(currentProjected, baselineProjected);
        var currentIds = currentProjected.Select(entry => entry.JournalEntryId).Order().ToArray();
        var priorIds = baselineProjected.Select(entry => entry.JournalEntryId).Order().ToArray();
        var hash = Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = closingBalances ? "posted-period-closing-balance-comparison-v2" : "posted-period-comparison-v2",
            Book = book,
            AsOf = asOf,
            Current = currentWindow,
            Baseline = baselineWindow,
            AccountingBasis = selectedBasis,
            Dimensions = dimensions,
            Lines = lines,
            CurrentJournalIds = currentIds,
            BaselineJournalIds = priorIds,
            // Labels, evidence and source operands can change without changing totals or journal
            // IDs. Pin the retained content too, before admitting any explanation of a viewed row.
            SourceFingerprint = currentBasisRecords.Length == observed.Current.Count && baselineBasisRecords.Length == observed.Baseline.Count
                ? observed.Fingerprint
                : Fingerprint(currentBasisRecords, baselineBasisRecords)
        }));
        var result = new PostedPeriodComparisonDto("Ready", null, DateTimeOffset.UtcNow, asOf, bookId, book.FundProfileId, book.DisplayName,
            selectedBasis, book.BaseCurrency, book.AccountingPolicyId, book.AccountingPolicyVersion,
            currentWindow, baselineWindow, lines, currentIds, priorIds, hash, dimensions, measure);
        if (explainAccountKey is not null)
        {
            ct.ThrowIfCancellationRequested();
            result = result with
            {
                Explanation = !Sha256Digest.FixedEquals(expectedPopulationHash!, hash)
                    ? PostedBalanceExplanationEngine.Unavailable(result, explainAccountKey, "StalePopulation",
                        "The retained comparison population or its provenance changed. Refresh the comparison before requesting an explanation.")
                    : HasSourceDimensionMismatch(currentBasisRecords, currentProjected, explainAccountKey)
                        || HasSourceDimensionMismatch(baselineBasisRecords, baselineProjected, explainAccountKey)
                        ? PostedBalanceExplanationEngine.Unavailable(result, explainAccountKey, "Unavailable",
                            "A contributing posted line's dimensional scope disagrees with its retained posting. The explanation cannot substitute another entity, account or financial scope.")
                    : PostedBalanceExplanationEngine.Build(result, explainAccountKey,
                        currentBasisRecords, baselineBasisRecords, currentProjected, baselineProjected)
            };
        }
        return result;

        PostedPeriodComparisonDto Result(string status, string reason, PostedPeriodComparisonRangeDto? range)
        {
            var unavailable = new PostedPeriodComparisonDto(status, reason, DateTimeOffset.UtcNow, asOf, bookId, book.FundProfileId, book.DisplayName,
                selectedBasis, book.BaseCurrency, book.AccountingPolicyId, book.AccountingPolicyVersion,
                CurrentRange(current, asOf), range, [], [], [], null, dimensions, measure);
            return explainAccountKey is null ? unavailable : unavailable with
            {
                Explanation = PostedBalanceExplanationEngine.Unavailable(unavailable, explainAccountKey, "Unavailable", reason)
            };
        }

        async Task<Observation> ReadObservationAsync()
        {
            if (periodEnds is null)
                return new(await ReadMovementAsync(currentWindow).ConfigureAwait(false),
                    await ReadMovementAsync(baselineWindow).ConfigureAwait(false));

            // Validate the entire book, including postings beyond the knowledge cutoff. Each
            // observation gets a fresh population, shared only by its two closing windows.
            var population = await journals.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: bookId), ct).ConfigureAwait(false);
            var journalIds = new HashSet<Guid>(population.Count);
            var contributions = new List<(LedgerJournalEntryRecord Record, bool Current, bool Baseline)>();
            foreach (var record in population)
            {
                if (!periodEnds.TryGetValue(record.PeriodId, out var periodEnd))
                    throw new ClosingBalanceUnavailableException("Some postings are not assigned to an accounting period of this ledger book, so closing balances cannot be established.");
                journalIds.Add(record.Entry.JournalEntryId);
                if (record.CreatedAt > asOf)
                    continue;
                var inCurrent = ContributesToClose(record, periodEnd, currentWindow);
                var inBaseline = ContributesToClose(record, periodEnd, baselineWindow);
                if (inCurrent || inBaseline)
                    contributions.Add((record, inCurrent, inBaseline));
            }
            if (journalIds.Count != population.Count)
                throw new InvalidDataException("The retained journal population contains duplicate source identities.");

            var currentClose = new List<LedgerJournalEntryRecord>();
            var baselineClose = new List<LedgerJournalEntryRecord>();
            foreach (var (record, inCurrent, inBaseline) in contributions.OrderBy(item => item.Record.GlobalSequence))
            {
                if (inCurrent)
                    currentClose.Add(record);
                if (inBaseline)
                    baselineClose.Add(record);
            }
            return new(currentClose, baselineClose);
        }

        async Task<IReadOnlyList<LedgerJournalEntryRecord>> ReadMovementAsync(PostedPeriodComparisonRangeDto range)
        {
            var population = await journals.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: bookId,
                PeriodId: range.PeriodId, EffectiveFrom: range.RangeStart, EffectiveTo: range.RangeEnd), ct).ConfigureAwait(false);
            if (population.Any(record => record.PeriodId != range.PeriodId)
                || population.Select(record => record.Entry.JournalEntryId).Distinct().Count() != population.Count)
                throw new InvalidDataException("The retained journal population contains foreign or duplicate source identities.");
            return population.Where(record => record.CreatedAt <= asOf)
                .Where(record => EffectiveDate(record) >= range.RangeStart && EffectiveDate(record) <= range.RangeEnd)
                .OrderBy(record => record.GlobalSequence).ToArray();
        }

        // A closing balance is every posting in the book's earlier periods plus this period's postings
        // to the range end. Membership is by posting period, the unit that close locks, not by date.
        static bool ContributesToClose(LedgerJournalEntryRecord record, DateOnly periodEnd, PostedPeriodComparisonRangeDto range)
            => record.PeriodId == range.PeriodId
                ? EffectiveDate(record) <= range.RangeEnd
                : periodEnd < range.PeriodStart;

        static DateOnly EffectiveDate(LedgerJournalEntryRecord record)
            => record.Entry.Metadata.EffectiveDate ?? DateOnly.FromDateTime(record.Entry.Timestamp.UtcDateTime);
    }

    /// <summary>
    /// Closing-balance windows: the current period to the cutoff (partial while open), against the
    /// baseline period's full close.
    /// </summary>
    public static (PostedPeriodComparisonRangeDto Current, PostedPeriodComparisonRangeDto? Baseline, string? Reason)
        SelectClosingWindows(LedgerAccountingPeriod current, LedgerAccountingPeriod baseline, DateTimeOffset asOf)
    {
        var range = CurrentRange(current, asOf);
        if (current.StartDate > current.EndDate || baseline.StartDate > baseline.EndDate || range.RangeEnd < range.RangeStart)
            return (range, null, "The closing-balance date is unavailable for this cutoff.");
        return (range, new(baseline.PeriodId, baseline.Label, baseline.StartDate, baseline.EndDate,
            baseline.StartDate, baseline.EndDate, false, baseline.Status), null);
    }

    public static (PostedPeriodComparisonRangeDto Current, PostedPeriodComparisonRangeDto? Baseline, string? Reason)
        SelectWindows(LedgerAccountingPeriod current, LedgerAccountingPeriod baseline, DateTimeOffset asOf)
    {
        var range = CurrentRange(current, asOf);
        if (current.StartDate > current.EndDate || baseline.StartDate > baseline.EndDate || range.RangeEnd < range.RangeStart)
            return (range, null, "The fiscal comparison interval is unavailable for this cutoff.");
        var priorEnd = baseline.EndDate;
        if (range.IsPartial)
        {
            priorEnd = baseline.StartDate.AddDays(range.RangeEnd.DayNumber - range.RangeStart.DayNumber);
            if (priorEnd > baseline.EndDate)
                return (range, null, "The prior fiscal period cannot supply an equivalent elapsed interval.");
        }
        return (range, new(baseline.PeriodId, baseline.Label, baseline.StartDate, baseline.EndDate,
            baseline.StartDate, priorEnd, priorEnd < baseline.EndDate, baseline.Status), null);
    }

    private static PostedPeriodComparisonRangeDto CurrentRange(LedgerAccountingPeriod period, DateTimeOffset asOf)
    {
        var cutoff = DateOnly.FromDateTime(asOf.UtcDateTime);
        var end = cutoff < period.EndDate ? cutoff : period.EndDate;
        return new(period.PeriodId, period.Label, period.StartDate, period.EndDate, period.StartDate, end,
            end < period.EndDate || !IsCompleted(period), period.Status);
    }

    private static bool IsCompleted(LedgerAccountingPeriod period)
        => period.Status is "SoftClosed" or "HardClosed";

    private sealed record Observation(IReadOnlyList<LedgerJournalEntryRecord> Current, IReadOnlyList<LedgerJournalEntryRecord> Baseline)
    {
        public string Fingerprint { get; } = PostedPeriodComparisonService.Fingerprint(Current, Baseline);
    }

    private static string Fingerprint(IReadOnlyList<LedgerJournalEntryRecord> current, IReadOnlyList<LedgerJournalEntryRecord> baseline)
        => Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new { current, baseline }));

    // Reuse the exact line / legacy line-tag / journal-tag precedence that journal proof and
    // posted comparisons use. Financial Operations must not invent a second dimension mapping.
    private static bool HasSourceDimensionMismatch(IReadOnlyList<LedgerJournalEntryRecord> source,
        IReadOnlyList<LedgerJournalEntryDto> projected, string accountKey)
    {
        var records = source.ToLookup(record => record.Entry.JournalEntryId);
        foreach (var journal in projected)
        {
            foreach (var line in journal.Lines.Where(line => PostedComparisonAccountIdentity.CreateKey(line) == accountKey))
            {
                var matchingRecords = records[journal.JournalEntryId].Take(2).ToArray();
                if (matchingRecords.Length != 1)
                    return true;
                var record = matchingRecords[0];
                var matchingLines = record.Entry.Lines.Where(raw => raw.EntryId == line.EntryId).Take(2).ToArray();
                if (matchingLines.Length != 1)
                    return true;
                var sourceDimensions = LedgerEndpoints.ResolveLineDimensions(record, matchingLines[0]);
                if (PostedComparisonAccountIdentity.CreateKey(line with { Dimensions = sourceDimensions }) != accountKey)
                    return true;
            }
        }
        return false;
    }

    public static IReadOnlyList<PostedPeriodComparisonLineDto> CompareLines(
        IReadOnlyList<LedgerJournalEntryDto> current, IReadOnlyList<LedgerJournalEntryDto> baseline)
    {
        if (current.Concat(baseline).Select(entry => entry.AccountingBasis).Distinct().Take(2).Count() > 1)
            throw new InvalidDataException("Comparison aggregation requires one explicit accounting basis.");
        var rows = current.SelectMany(entry => entry.Lines).Select(line => (Line: line, Current: true))
            .Concat(baseline.SelectMany(entry => entry.Lines).Select(line => (Line: line, Current: false)));
        return rows.GroupBy(row => PostedComparisonAccountIdentity.CreateKey(row.Line), StringComparer.Ordinal).Select(group =>
        {
            var identity = group.First().Line;
            if (!Enum.TryParse<LedgerAccountType>(identity.AccountType, out var accountType))
                throw new InvalidDataException("The posted account type is unsupported.");
            var currentDebit = group.Where(row => row.Current).Sum(row => row.Line.Debit);
            var currentCredit = group.Where(row => row.Current).Sum(row => row.Line.Credit);
            var priorDebit = group.Where(row => !row.Current).Sum(row => row.Line.Debit);
            var priorCredit = group.Where(row => !row.Current).Sum(row => row.Line.Credit);
            var currentBalance = Meridian.Ledger.Ledger.CalculateNetBalance(accountType, currentDebit, currentCredit);
            var priorBalance = Meridian.Ledger.Ledger.CalculateNetBalance(accountType, priorDebit, priorCredit);
            var change = currentBalance - priorBalance;
            return new PostedPeriodComparisonLineDto(group.Key, identity.AccountName,
                identity.AccountType, identity.Symbol, identity.FinancialAccountId, currentDebit, currentCredit,
                currentBalance, priorDebit, priorCredit, priorBalance, change,
                Meridian.Contracts.Workstation.PeriodChange.Percent(currentBalance, priorBalance), identity.Dimensions)
            { SecurityId = identity.SecurityId };
        }).OrderBy(line => line.AccountType, StringComparer.Ordinal)
            .ThenBy(line => line.AccountName, StringComparer.Ordinal).ThenBy(line => line.AccountKey, StringComparer.Ordinal).ToArray();
    }
}

/// <summary>The retained population cannot establish closing balances; reported as Unavailable, never thrown to the caller.</summary>
internal sealed class ClosingBalanceUnavailableException(string message) : Exception(message);
