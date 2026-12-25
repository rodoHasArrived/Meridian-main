using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Ledger;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster.CorporateActions;

/// <summary>Returns the ids of the supplied books that the caller may read.</summary>
public delegate Task<IReadOnlySet<Guid>> CorporateActionImpactBookAuthorizer(
    IReadOnlyList<LedgerBookRecord> books, CancellationToken ct);

/// <summary>
/// Lists the lots and posted journals a source proposal could affect, before anyone accepts it.
/// Lots come from the retained lot history on the day before each ex-date, with the cost each had then. Journals are a superset:
/// every journal in the caller's books that touches the security since the earliest ex-date, each
/// marked by whether it records the corporate action. No store holds a complete list of the journals
/// an action caused, so the preview never claims one, never calculates a money effect and never writes.
/// </summary>
public sealed class CorporateActionImpactPreviewService(
    ICorporateActionOperationsService operations,
    ISecurityMasterQueryService securities,
    IInstrumentPositionProjectionStore positions,
    ILedgerJournalStore ledger,
    IFundProfileTenancyRegistry tenancy,
    CorporateActionImpactBookAuthorizer authorizeBooks,
    ILogger<CorporateActionImpactPreviewService> logger,
    TimeProvider? timeProvider = null)
{
    /// <summary>Most lots and most journals returned; the counts always cover everything found.</summary>
    public const int MaximumRows = 200;

    private const int CaseLimit = 500;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>Builds the preview, or returns null when the proposal does not exist.</summary>
    public async Task<CorporateActionImpactPreviewDto?> GetAsync(
        Guid proposalId, string tenantId, string companyId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(companyId);
        var proposal = await operations.GetSourceProposalAsync(proposalId, ct).ConfigureAwait(false);
        if (proposal is null)
            return null;

        var read = new Read();
        var (isCorrection, chain, superseded) = await ResolvePredecessorAsync(proposal, read, ct).ConfigureAwait(false);
        if (isCorrection && superseded is null)
            return Build(proposal, true, null, [], null, 0, read);

        DateOnly[] exDates = superseded is null
            ? [proposal.ProposedAction.ExDate]
            : [proposal.ProposedAction.ExDate, superseded.ExDate];
        var holdingDates = exDates.Distinct().Order().Select(static date => date.AddDays(-1)).ToArray();
        DateOnly? journalsFrom = isCorrection
            ? chain.Select(static action => action.ExDate).Append(proposal.ProposedAction.ExDate).Min()
            : null;

        var books = await ListReadableBooksAsync(tenantId, companyId, read, ct).ConfigureAwait(false);
        var tickers = books.Count == 0 ? null : await ReadTickersAsync(proposal.SecurityId, read, ct).ConfigureAwait(false);
        await ReadUnidentifiedLotsAsync(proposal.SecurityId, books, tickers, holdingDates, read, ct).ConfigureAwait(false);
        await ReadLotsAsync(proposal.SecurityId, books, holdingDates, read, ct).ConfigureAwait(false);
        if (journalsFrom is { } from)
        {
            var chainIds = chain.Select(static action => action.CorpActId).ToHashSet();
            await ReadJournalsAsync(proposal.SecurityId, tenantId, companyId, chainIds, tickers, books, from, read, ct).ConfigureAwait(false);
        }

        return Build(proposal, isCorrection, superseded, holdingDates, journalsFrom, books.Count, read);
    }

    private CorporateActionImpactPreviewDto Build(
        CorporateActionSourceProposalDto proposal, bool isCorrection, CorporateActionDto? superseded,
        IReadOnlyList<DateOnly> holdingDates, DateOnly? journalsFrom, int bookCount, Read read)
        => new(
            proposal.ProposalId, proposal.Version, proposal.SecurityId, isCorrection, proposal.ProposedAction, superseded,
            holdingDates, journalsFrom, bookCount,
            read.Lots.Take(MaximumRows).ToArray(), read.Lots.DistinctBy(static lot => lot.TaxLotRecordId).Count(), read.Lots.Count,
            read.Journals, read.JournalCount, read.IsComplete, read.Issues, _timeProvider.GetUtcNow());

    // Mirrors acceptance: the nearest accepted ancestor is the predecessor, and a declared predecessor
    // that disagrees with it is refused there, so it is reported here instead of being resolved.
    private async Task<(bool IsCorrection, IReadOnlyList<CorporateActionDto> Chain, CorporateActionDto? Superseded)> ResolvePredecessorAsync(
        CorporateActionSourceProposalDto proposal, Read read, CancellationToken ct)
    {
        var predecessorId = proposal.ProposedAction.SupersedesCorpActId;
        if (proposal.SupersedesProposalId is { } parentProposalId)
        {
            Guid? ancestorId;
            try
            {
                ancestorId = await CorporateActionSourceAncestry.ResolveAcceptedAncestorAsync(
                    proposal, parentProposalId, operations.GetSourceProposalAsync, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is CorporateActionSourceConflictException or CorporateActionNotFoundException)
            {
                read.Fail(CorporateActionImpactIssueCodes.PredecessorConflict,
                    "The earlier versions of this proposal do not form one chain, so the replaced action is unknown.");
                return (true, [], null);
            }

            if (predecessorId is { } declaredId && declaredId != ancestorId)
            {
                read.Fail(CorporateActionImpactIssueCodes.PredecessorConflict,
                    "The action this proposal says it replaces is not the one accepted earlier. Acceptance will be refused.");
                return (true, [], null);
            }

            predecessorId = ancestorId;
        }

        if (predecessorId is not { } supersededId)
            return (false, [], null);

        // The raw rows are needed: journals can name any version in the chain, including replaced ones.
        var actions = await securities.GetCorporateActionsAsync(proposal.SecurityId, ct).ConfigureAwait(false);
        var superseded = actions.FirstOrDefault(action => action.CorpActId == supersededId);
        if (superseded is null)
        {
            read.Fail(CorporateActionImpactIssueCodes.PredecessorMissing,
                "The action this proposal replaces is not in the Security Master, so its effects cannot be looked up.");
            return (true, [], null);
        }

        var chain = CorporateActionEffectiveStateProjector.Project(actions, _timeProvider.GetUtcNow())
            .Where(state => state.Timeline.Any(action => action.CorpActId == supersededId))
            .SelectMany(static state => state.Timeline)
            .Append(superseded)
            .DistinctBy(static action => action.CorpActId)
            .ToArray();
        return (true, chain, superseded);
    }

    // A book of another tenant, another company or no recorded owner is left out without a trace. A book
    // of the caller's own company that the caller may not read is reported, but not named or counted.
    private async Task<IReadOnlyList<LedgerBookRecord>> ListReadableBooksAsync(
        string tenantId, string companyId, Read read, CancellationToken ct)
    {
        try
        {
            var owned = new List<LedgerBookRecord>();
            var ownership = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var book in await ledger.ListLedgerBooksAsync(ct: ct).ConfigureAwait(false))
            {
                if (!ownership.TryGetValue(book.FundProfileId, out var isOwned))
                {
                    var owner = await tenancy.ResolveAsync(book.FundProfileId, ct).ConfigureAwait(false);
                    isOwned = owner is not null
                        && owner.IsHeldBy(tenantId)
                        && string.Equals(owner.CompanyId?.Trim(), companyId.Trim(), StringComparison.OrdinalIgnoreCase);
                    ownership.Add(book.FundProfileId, isOwned);
                }

                if (isOwned)
                    owned.Add(book);
            }

            var allowed = await authorizeBooks(owned, ct).ConfigureAwait(false);
            var readable = owned.Where(book => allowed.Contains(book.LedgerBookId))
                .OrderBy(static book => book.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static book => book.LedgerBookId)
                .ToArray();
            if (readable.Length != owned.Count)
                read.Fail(CorporateActionImpactIssueCodes.BooksWithheld,
                    "Your company has books you do not have access to. They were not searched.");
            return readable;
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            logger.LogWarning(ex, "Corporate-action impact preview could not list the caller's ledger books.");
            read.Fail(CorporateActionImpactIssueCodes.BooksUnavailable, "Your ledger books could not be read. No book was searched.");
            return [];
        }
    }

    // A lot saved without a security identity is invisible to the security-scoped lot read. Its quantity
    // and history cannot be trusted to this security, so the book is named and the lot is not listed.
    private async Task ReadUnidentifiedLotsAsync(
        Guid securityId, IReadOnlyList<LedgerBookRecord> books, IReadOnlyList<SecurityIdentifierDto>? tickers,
        IReadOnlyList<DateOnly> holdingDates, Read read, CancellationToken ct)
    {
        if (books.Count == 0)
            return;
        try
        {
            var groups = await ledger.ListUnidentifiedTaxLotGroupsAsync(
                books.Select(static book => book.LedgerBookId).ToArray(), holdingDates[0], holdingDates[^1], ct).ConfigureAwait(false);
            // A lot can carry the ticker in force when it was bought, so every ticker the security ever had counts.
            var everUsed = tickers?.Select(static ticker => ticker.Value.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool MayBeThisSecurity(LedgerUnidentifiedLotGroup group) => group.AccountSecurityId is { } accountSecurity
                ? accountSecurity == securityId
                : group.Symbol is null || everUsed is null || everUsed.Contains(group.Symbol.Trim());
            var affected = groups.Where(MayBeThisSecurity).Select(static group => group.LedgerBookId).ToHashSet();
            foreach (var book in books.Where(book => affected.Contains(book.LedgerBookId)))
                read.Fail(CorporateActionImpactIssueCodes.UnidentifiedLots,
                    $"{book.DisplayName}: some lots are not linked to any security and may be this one. They are not listed.", book.LedgerBookId);
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            logger.LogWarning(ex, "Corporate-action impact preview could not look for lots without a security identity.");
            read.Fail(CorporateActionImpactIssueCodes.UnidentifiedLotsUnreadable,
                "Lots that are not linked to any security could not be checked. Some may be this security.");
        }
    }

    private async Task ReadLotsAsync(
        Guid securityId, IReadOnlyList<LedgerBookRecord> books, IReadOnlyList<DateOnly> holdingDates, Read read, CancellationToken ct)
    {
        if (books.Count == 0)
            return;

        HashSet<Guid> holding;
        try
        {
            holding = (await ledger.ListLedgerBookIdsHoldingSecurityAsync(securityId, ct).ConfigureAwait(false)).ToHashSet();
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            logger.LogWarning(ex, "Corporate-action impact preview could not find the books holding security {SecurityId}.", securityId);
            read.Fail(CorporateActionImpactIssueCodes.LotBooksUnavailable, "The books that hold this security could not be found. Lots are unknown.");
            return;
        }

        foreach (var book in books.Where(book => holding.Contains(book.LedgerBookId)))
        {
            try
            {
                var (lots, costUnknown) = await ReadBookLotsAsync(securityId, book, holdingDates, read, ct).ConfigureAwait(false);
                read.Lots.AddRange(lots);
                if (costUnknown)
                    read.Note(CorporateActionImpactIssueCodes.LotCostUnavailable,
                        $"{book.DisplayName}: the cost of some lots on the date shown could not be established. It is shown as unknown.", book.LedgerBookId);
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                logger.LogWarning(ex, "Corporate-action impact preview could not read lots of security {SecurityId} in book {LedgerBookId}.",
                    securityId, book.LedgerBookId);
                read.Fail(CorporateActionImpactIssueCodes.BookLotsUnreadable, $"{book.DisplayName}: lots could not be read.", book.LedgerBookId);
            }
        }
    }

    private async Task<(IReadOnlyList<CorporateActionImpactLotDto> Lots, bool CostUnknown)> ReadBookLotsAsync(
        Guid securityId, LedgerBookRecord book, IReadOnlyList<DateOnly> holdingDates, Read read, CancellationToken ct)
    {
        var lots = new List<CorporateActionImpactLotDto>();
        var costUnknown = false;
        var positionFound = false;
        foreach (var date in holdingDates)
        {
            var snapshot = await positions.GetAsOfAsync(securityId, book.LedgerBookId, date, ct).ConfigureAwait(false);
            var held = new List<(LedgerTaxLotRecord Record, string Side)>();
            foreach (var position in snapshot.BookPositions)
            {
                positionFound = true;
                var open = await ledger.ListOpenTaxLotsByAssetScopeAsync(
                    book.LedgerBookId, securityId, position.PositionId, date, ct).ConfigureAwait(false);
                held.AddRange(open.Where(static lot => lot.OpenQuantity > 0m).Select(lot => (lot, position.PositionSide)));
            }

            var states = await ReadStatesAsOfAsync(book, held.Select(static item => item.Record), date, ct).ConfigureAwait(false);
            foreach (var (record, side) in held.OrderBy(static item => item.Record.AcquiredDate)
                .ThenBy(static item => item.Record.LotId, StringComparer.Ordinal))
            {
                var state = states.GetValueOrDefault(record.TaxLotRecordId);
                var cost = state?.OpenQuantity == record.OpenQuantity ? TryProject(state)?.OpenFunctionalCostBasis : null;
                costUnknown |= cost is null;
                var isFace = record.HasFaceValueTerms || record.Acquisition?.QuantityBasis == LotQuantityBasis.Face;
                lots.Add(new CorporateActionImpactLotDto(
                    book.LedgerBookId, book.DisplayName, record.TaxLotRecordId, record.LotId, date, side,
                    isFace ? record.OpenQuantity * LedgerTaxLotFaceValueTerms.LedgerLotParBasis : record.OpenQuantity,
                    isFace ? nameof(LotQuantityBasis.Face) : record.Acquisition?.QuantityBasis.ToString(),
                    cost,
                    record.Acquisition?.FunctionalCurrency ?? record.Currency));
            }
        }

        // A position opened after the holding dates is a real "not held then". No position at any date means
        // the book's lots cannot be reached through the lot read at all, which must not look like "none".
        if (!positionFound)
        {
            var current = await positions.GetSecurityAsync(securityId, ct).ConfigureAwait(false);
            if (!current.BookPositions.Any(position => position.BookContext.LedgerBookId == book.LedgerBookId))
                read.Fail(CorporateActionImpactIssueCodes.NoBookPosition,
                    $"{book.DisplayName}: this book has lots of this security but no position record, so its lots cannot be listed.", book.LedgerBookId);
        }

        return (lots, costUnknown);
    }

    // The lot read restates quantity but keeps today's cost. A lot no posting ever changed still has the
    // cost it was bought at; every other lot needs its retained state on the date.
    private async Task<IReadOnlyDictionary<Guid, LedgerTaxLotRecord>> ReadStatesAsOfAsync(
        LedgerBookRecord book, IEnumerable<LedgerTaxLotRecord> held, DateOnly date, CancellationToken ct)
    {
        var states = held.DistinctBy(static lot => lot.TaxLotRecordId).ToDictionary(static lot => lot.TaxLotRecordId);
        var changed = states.Values.Where(static lot => lot.OriginatingMutationBatchId is not null
            || lot.LastMutationBatchId is not null || lot.BasisAdjustment is not null).Select(static lot => lot.TaxLotRecordId).ToArray();
        if (changed.Length == 0)
            return states;
        foreach (var id in changed)
            states.Remove(id);
        try
        {
            foreach (var state in await ledger.ListTaxLotStatesAsOfAsync(book.LedgerBookId, changed, date, ct).ConfigureAwait(false))
                states[state.TaxLotRecordId] = state;
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            logger.LogWarning(ex, "Corporate-action impact preview could not read past lot cost in book {LedgerBookId}.", book.LedgerBookId);
        }

        return states;
    }

    private static OpenLotDto? TryProject(LedgerTaxLotRecord record)
    {
        try
        {
            return record.ToOpenLot();
        }
        catch (Exception ex) when (ex is LedgerValidationException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private async Task ReadJournalsAsync(
        Guid securityId, string tenantId, string companyId, IReadOnlySet<Guid> chainIds,
        IReadOnlyList<SecurityIdentifierDto>? identifiers, IReadOnlyList<LedgerBookRecord> books, DateOnly from, Read read, CancellationToken ct)
    {
        if (books.Count == 0)
            return;

        // Tickers in force at any time since the first date searched, so a later rename does not hide older entries.
        var tickers = (identifiers ?? [])
            .Where(ticker => ticker.ValidTo is not { } until || DateOnly.FromDateTime(until.UtcDateTime) >= from)
            .Select(static ticker => ticker.Value.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var caseJournalIds = await ReadCaseJournalIdsAsync(securityId, tenantId, companyId, chainIds, read, ct).ConfigureAwait(false);

        // Every book of the company is searched, not only those holding a lot: a journal can exist without one.
        var records = new Dictionary<Guid, (LedgerJournalEntryRecord Record, LedgerBookRecord Book)>();
        foreach (var book in books)
        {
            try
            {
                foreach (var record in await ledger.QueryAsync(
                    new LedgerJournalEntryQuery(LedgerBookId: book.LedgerBookId, EffectiveFrom: from), ct).ConfigureAwait(false))
                {
                    if (AccountingDate(record) >= from)
                        records.TryAdd(record.Entry.JournalEntryId, (record, book));
                }
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                logger.LogWarning(ex, "Corporate-action impact preview could not read journals in book {LedgerBookId}.", book.LedgerBookId);
                read.Fail(CorporateActionImpactIssueCodes.BookJournalsUnreadable, $"{book.DisplayName}: journals could not be read.", book.LedgerBookId);
            }
        }

        var periods = new Dictionary<Guid, LedgerAccountingPeriod?>();
        var booksById = books.ToDictionary(static book => book.LedgerBookId);
        foreach (var journalId in caseJournalIds.Where(id => !records.ContainsKey(id)))
            await AddCaseJournalAsync(journalId, booksById, records, periods, read, ct).ConfigureAwait(false);

        var reasons = Classify(securityId, chainIds, tickers, caseJournalIds, records.Values.Select(static item => item.Record).ToArray());
        var ordered = reasons
            .Select(pair => (records[pair.Key].Record, records[pair.Key].Book, Reason: pair.Value))
            .OrderByDescending(static item => IsRecorded(item.Reason))
            .ThenByDescending(static item => AccountingDate(item.Record))
            .ThenByDescending(static item => item.Record.GlobalSequence)
            .ToArray();
        read.JournalCount = ordered.Length;
        foreach (var (record, book, reason) in ordered.Take(MaximumRows))
        {
            var period = await ReadPeriodAsync(record.PeriodId, periods, read, ct).ConfigureAwait(false);
            read.Journals.Add(new CorporateActionImpactJournalDto(
                record.Entry.JournalEntryId, book.LedgerBookId, book.DisplayName, record.PeriodId, period?.Label, period?.Status,
                AccountingDate(record), record.Entry.Description, record.Entry.Lines.Sum(static line => line.Debit), book.BaseCurrency,
                IsRecorded(reason) ? CorporateActionImpactLinks.RecordedLink : CorporateActionImpactLinks.NoRecordedLink, reason));
        }
    }

    // Every ticker the security has had, or null when they could not be read.
    private async Task<IReadOnlyList<SecurityIdentifierDto>?> ReadTickersAsync(Guid securityId, Read read, CancellationToken ct)
    {
        try
        {
            var detail = await securities.GetByIdAsync(securityId, ct).ConfigureAwait(false);
            if (detail is not null)
            {
                return detail.Identifiers
                    .Where(static identifier => identifier.Kind == SecurityIdentifierKind.Ticker
                        && !string.IsNullOrWhiteSpace(identifier.Value))
                    .ToArray();
            }
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            logger.LogWarning(ex, "Corporate-action impact preview could not read tickers of security {SecurityId}.", securityId);
        }

        read.Fail(CorporateActionImpactIssueCodes.TickersUnavailable,
            "The security's tickers could not be read. Lots and journals that record only a ticker cannot be matched.");
        return null;
    }

    private async Task<IReadOnlySet<Guid>> ReadCaseJournalIdsAsync(
        Guid securityId, string tenantId, string companyId, IReadOnlySet<Guid> chainIds, Read read, CancellationToken ct)
    {
        try
        {
            var cases = await operations.ListCasesAsync(tenantId, companyId, securityId, state: null, CaseLimit, ct).ConfigureAwait(false);
            if (cases.Count >= CaseLimit)
                read.Fail(CorporateActionImpactIssueCodes.CaseListTruncated,
                    $"Only the latest {CaseLimit} corporate-action cases were checked for linked journals.");
            return cases.Where(item => chainIds.Contains(item.CorporateActionId))
                .Select(static item => item.AccountingStatus?.PostedJournalEntryId)
                .OfType<Guid>()
                .ToHashSet();
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            logger.LogWarning(ex, "Corporate-action impact preview could not read cases for security {SecurityId}.", securityId);
            read.Fail(CorporateActionImpactIssueCodes.CasesUnavailable, "Corporate-action cases could not be read. Their journals may be shown without a link.");
            return new HashSet<Guid>();
        }
    }

    // A case can post before the first ex-date searched, so its journal is fetched by id. It is listed only
    // when its period belongs to a book this caller may read.
    private async Task AddCaseJournalAsync(
        Guid journalId, IReadOnlyDictionary<Guid, LedgerBookRecord> books,
        Dictionary<Guid, (LedgerJournalEntryRecord Record, LedgerBookRecord Book)> records,
        Dictionary<Guid, LedgerAccountingPeriod?> periods, Read read, CancellationToken ct)
    {
        try
        {
            var record = (await ledger.QueryAsync(new LedgerJournalEntryQuery(JournalEntryId: journalId), ct).ConfigureAwait(false))
                .FirstOrDefault(candidate => candidate.Entry.JournalEntryId == journalId);
            if (record is not null
                && await ReadPeriodAsync(record.PeriodId, periods, read, ct).ConfigureAwait(false) is { LedgerBookId: { } bookId }
                && books.TryGetValue(bookId, out var book))
            {
                records.TryAdd(journalId, (record, book));
                return;
            }
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            logger.LogWarning(ex, "Corporate-action impact preview could not read case journal {JournalEntryId}.", journalId);
        }

        read.Fail(CorporateActionImpactIssueCodes.LinkedJournalNotFound,
            "A journal posted by a corporate-action case could not be found in the books you can read.");
    }

    private async Task<LedgerAccountingPeriod?> ReadPeriodAsync(
        Guid periodId, Dictionary<Guid, LedgerAccountingPeriod?> periods, Read read, CancellationToken ct)
    {
        if (periods.TryGetValue(periodId, out var known))
            return known;
        LedgerAccountingPeriod? period = null;
        try
        {
            period = await ledger.GetPeriodAsync(periodId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            logger.LogWarning(ex, "Corporate-action impact preview could not read accounting period {PeriodId}.", periodId);
        }

        if (period is null)
            read.Fail(CorporateActionImpactIssueCodes.PeriodUnavailable, "Some accounting periods could not be read. Their status is shown as unknown.");
        periods.Add(periodId, period);
        return period;
    }

    private static Dictionary<Guid, string> Classify(
        Guid securityId, IReadOnlySet<Guid> chainIds, IReadOnlySet<string> tickers, IReadOnlySet<Guid> caseJournalIds,
        IReadOnlyList<LedgerJournalEntryRecord> records)
    {
        var reasons = new Dictionary<Guid, string>();
        foreach (var record in records)
        {
            if (DividendJournalKeys.TryReadCorporateActionId(record.Entry.Metadata.IdempotencyKey, out var actionId) && chainIds.Contains(actionId))
                reasons.Add(record.Entry.JournalEntryId, CorporateActionImpactLinkReasons.DividendPosting);
            else if (caseJournalIds.Contains(record.Entry.JournalEntryId))
                reasons.Add(record.Entry.JournalEntryId, CorporateActionImpactLinkReasons.ProcessingCase);
        }

        // A reversal can itself be adjusted, so follow parents until nothing new is linked.
        var linked = reasons.Keys.Concat(caseJournalIds).ToHashSet();
        int before;
        do
        {
            before = linked.Count;
            foreach (var record in records.Where(record => record.SourceJournalEntryId is { } parent
                && linked.Contains(parent) && !linked.Contains(record.Entry.JournalEntryId)))
            {
                linked.Add(record.Entry.JournalEntryId);
                reasons.Add(record.Entry.JournalEntryId, CorporateActionImpactLinkReasons.FollowsLinkedJournal);
            }
        }
        while (linked.Count != before);

        foreach (var record in records.Where(record => !reasons.ContainsKey(record.Entry.JournalEntryId)))
        {
            if (IdentifiesSecurity(record.Entry, securityId))
                reasons.Add(record.Entry.JournalEntryId, CorporateActionImpactLinkReasons.SecurityOnLine);
            else if (MatchesTickerOnly(record.Entry, tickers))
                reasons.Add(record.Entry.JournalEntryId, CorporateActionImpactLinkReasons.SymbolOnly);
        }

        return reasons;
    }

    private static bool IdentifiesSecurity(JournalEntry entry, Guid securityId)
        => entry.Metadata.SecurityId == securityId
            || entry.Lines.Any(line => line.Account.SecurityId == securityId || line.Dimensions?.InstrumentId == securityId);

    // A ticker counts only where nothing identifies the security: a line or entry that names another
    // security keeps that identity whatever its ticker says.
    private static bool MatchesTickerOnly(JournalEntry entry, IReadOnlySet<string> tickers)
    {
        bool Matches(string? symbol) => symbol?.Trim() is { Length: > 0 } ticker && tickers.Contains(ticker);
        return entry.Metadata.SecurityId is null
            && entry.Lines.Any(line => line.Account.SecurityId is null && line.Dimensions?.InstrumentId is null
                && Matches(line.Account.Symbol ?? entry.Metadata.Symbol));
    }

    private static bool IsRecorded(string reason)
        => reason is not (CorporateActionImpactLinkReasons.SecurityOnLine or CorporateActionImpactLinkReasons.SymbolOnly);

    private static DateOnly AccountingDate(LedgerJournalEntryRecord record)
        => record.Entry.Metadata.EffectiveDate ?? DateOnly.FromDateTime(record.Entry.Timestamp.UtcDateTime);

    private static bool IsReadFailure(Exception ex) => ex is not (OperationCanceledException or OutOfMemoryException);

    /// <summary>What one preview has found so far.</summary>
    private sealed class Read
    {
        public List<CorporateActionImpactLotDto> Lots { get; } = [];
        public List<CorporateActionImpactJournalDto> Journals { get; } = [];
        public int JournalCount { get; set; }
        public List<CorporateActionImpactIssueDto> Issues { get; } = [];
        public bool IsComplete { get; private set; } = true;

        /// <summary>Records something that could not be read or established.</summary>
        public void Fail(string code, string message, Guid? ledgerBookId = null)
        {
            IsComplete = false;
            Note(code, message, ledgerBookId);
        }

        public void Note(string code, string message, Guid? ledgerBookId = null)
        {
            var issue = new CorporateActionImpactIssueDto(code, message, ledgerBookId);
            if (!Issues.Contains(issue))
                Issues.Add(issue);
        }
    }
}
