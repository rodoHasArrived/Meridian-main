using System.Globalization;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Evidence;
using Microsoft.Extensions.Logging;
using Kinds = Meridian.Contracts.SecurityMaster.SecurityRevisionUsageKinds;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// What the caller may read. A null source or false flag means that part is named as untraced rather
/// than reported as unused.
/// </summary>
internal sealed record SecurityRevisionUsageAccess(
    StrategyRunReadScope Scope,
    bool CanReadLedger,
    bool CanReadStrategies,
    ReportAccessQueryContext? ReportAccess,
    Func<Guid, Task<string?>> ResolveReadableBookFundAsync,
    Func<int, CancellationToken, Task<IReadOnlyList<BondValuationRevisionUse>>>? FindValuationsAsync,
    Func<int, CancellationToken, Task<IReadOnlyList<LedgerSecurityRevisionUse>>>? FindPostingsAsync);

/// <summary>
/// Lists retained records that recorded one Security Master revision as their input. Every read is
/// bounded by the caller's tenant, company and permissions. Nothing is recalculated.
/// </summary>
internal sealed class SecurityRevisionUsageReader(
    IAssetAccountingEventProjectionStore? events,
    IStrategyRepository? runs,
    StrategyBuilderEvidenceStore? research,
    ReportPackWorkflowService? reports,
    ILogger? logger = null)
{
    /// <summary>Most items listed from one source.</summary>
    public const int MaxItemsPerSource = 200;

    /// <summary>Most retained records read from a source that has no index by security version.</summary>
    public const int MaxScannedPerSource = 500;

    public async Task<SecurityRevisionUsageDto> ReadAsync(Guid securityId, long version,
        SecurityRevisionUsageAccess access, CancellationToken ct)
    {
        var items = new List<SecurityRevisionUsageItemDto>();
        var gaps = new List<SecurityRevisionUsageGapDto>();
        var truncated = false;

        // Reports do not pin a version. Match each cited journal within its own authorized fund.
        // Null means neither accounting path established a usable set of journals.
        Dictionary<Guid, string>? traced = null;
        await ReadSourceAsync(Kinds.AccountingEventProjection, ReadAccountingAsync).ConfigureAwait(false);
        await ReadSourceAsync(Kinds.TaxLot, ReadPostingsAsync).ConfigureAwait(false);
        await ReadSourceAsync(Kinds.CertifiedReport, ReadReportsAsync).ConfigureAwait(false);
        // Even search completeness and truncation would reveal activity in other companies.
        gaps.Add(new(Kinds.CashFlowReceipt,
            "Cash-flow receipts are not shown because their tenant and company ownership cannot be verified."));
        await ReadSourceAsync(Kinds.BacktestRun, ReadBacktestsAsync).ConfigureAwait(false);
        await ReadSourceAsync(Kinds.StrategyEvidence, ReadResearchAsync).ConfigureAwait(false);
        gaps.Add(new(Kinds.JournalLeg,
            "Only instrument and position lines of traced acquisition or disposal batches are included. Other lines do not identify the security version."));
        await ReadSourceAsync(Kinds.PositionValuation, ReadValuationsAsync).ConfigureAwait(false);
        gaps.Add(new(Kinds.PriceReceipt,
            "Only price receipts linked to verified retained bond valuations are traced. Standalone receipts and older unindexed uses remain unknown."));
        return new(securityId, version, items, gaps, truncated);

        async Task ReadSourceAsync(string kind, Func<Task> read)
        {
            var before = items.Count;
            try
            {
                await read().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // One unreadable store must not look like "nothing used this revision".
                logger?.LogWarning(exception, "Security revision usage could not read {UsageKind}", kind);
                items.RemoveRange(before, items.Count - before);
                gaps.Add(new(kind, exception is NotSupportedException
                    ? "This host's store cannot be searched by security version."
                    : "The retained records could not be read."));
            }
        }

        async Task ReadPostingsAsync()
        {
            if (!access.CanReadLedger || access.FindPostingsAsync is null)
            {
                gaps.Add(new(Kinds.TaxLot, "Lot opening and relief require a signed-in session, ledger access and a searchable posting store."));
                return;
            }

            var found = await access.FindPostingsAsync(MaxItemsPerSource + 1, ct).ConfigureAwait(false);
            var shown = found.Take(MaxItemsPerSource).ToArray();
            var journals = traced is null ? new Dictionary<Guid, string>() : new(traced);
            foreach (var use in shown)
            {
                var day = AtStartOfDay(use.EffectiveDate);
                var action = use.MutationKind == "BasisRedistribution" ? "Basis redistribution" : use.MutationKind;
                var label = $"{action} · {use.AccountingBasis}";
                if (journals.TryAdd(use.JournalEntryId, use.FundProfileId))
                {
                    var posting = use.MutationKind == "BasisRedistribution" ? "Disposal" : action;
                    items.Add(new(Kinds.JournalEntry, use.JournalEntryId.ToString("D"), $"Journal for {posting} · {use.AccountingBasis}",
                        day, "Posted", use.JournalEntryId)
                    { LedgerBookId = use.LedgerBookId, PeriodId = use.PeriodId });
                }
                else if (!string.Equals(use.FundProfileId, journals[use.JournalEntryId], StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Conflicting funds for a posted journal.");
                var recordId = use.TaxLotRecordId ?? use.JournalLegId ?? throw new InvalidDataException("Missing posting reference.");
                items.Add(new(use.TaxLotRecordId.HasValue ? Kinds.TaxLot : Kinds.JournalLeg, recordId.ToString("D"),
                    label, day, "Posted", use.JournalEntryId)
                { LedgerBookId = use.LedgerBookId, PeriodId = use.PeriodId, MutationBatchId = use.MutationBatchId });
            }

            if (shown.Length > 0)
                traced = journals;
            truncated |= found.Count > MaxItemsPerSource;
            gaps.Add(new(Kinds.TaxLot,
                "Only posted acquisitions and disposals with their original security and position versions are traced. Older or unpinned lots remain unknown."));
        }

        async Task ReadValuationsAsync()
        {
            if (!access.CanReadLedger || access.FindValuationsAsync is null)
            {
                gaps.Add(new(Kinds.PositionValuation,
                    "Retained bond valuations require a signed-in session, ledger access and a searchable evidence store."));
                return;
            }

            var found = await access.FindValuationsAsync(MaxItemsPerSource + 1, ct).ConfigureAwait(false);
            var shown = found.Take(MaxItemsPerSource).OrderByDescending(use => use.ValuationDate)
                .ThenBy(use => use.CalculationId, StringComparer.Ordinal).ToArray();
            items.AddRange(shown.Select(use => new SecurityRevisionUsageItemDto(Kinds.PositionValuation, use.CalculationId,
                string.IsNullOrWhiteSpace(use.AccountingBasis) ? "Bond position valuation" : $"Bond position valuation · {use.AccountingBasis}",
                AtStartOfDay(use.ValuationDate), use.Status, null)
            { LedgerBookId = use.LedgerBookId, PriceReceiptId = use.PriceReceiptId }));
            items.AddRange(shown.DistinctBy(use => use.PriceReceiptId).Select(use =>
                new SecurityRevisionUsageItemDto(Kinds.PriceReceipt, use.PriceReceiptId.ToString("D"),
                    "Price selected for a retained bond valuation", use.PriceAsOf, "Retained", null)));
            truncated |= found.Count > MaxItemsPerSource;
            gaps.Add(new(Kinds.PositionValuation,
                "Only indexed bond valuations with exact revision and price evidence in accessible ledger books are included."));
        }

        async Task ReadAccountingAsync()
        {
            if (!access.CanReadLedger)
            {
                gaps.Add(new(Kinds.AccountingEventProjection, "A signed-in session and ledger access are required for accounting records."));
                return;
            }
            if (events is null)
            {
                gaps.Add(new(Kinds.AccountingEventProjection, "This host keeps no accounting event projections."));
                return;
            }

            var funds = new Dictionary<Guid, string>();
            foreach (var book in await events.ListBooksUsingSecurityVersionAsync(securityId, version, ct).ConfigureAwait(false))
            {
                if (await access.ResolveReadableBookFundAsync(book).ConfigureAwait(false) is { } fund)
                    funds[book] = fund;
            }

            IReadOnlyList<AssetAccountingEventRevisionUse> found = funds.Count == 0 ? []
                : await events.ListBySecurityVersionAsync(securityId, version, funds.Keys.ToArray(), MaxItemsPerSource + 1, ct)
                    .ConfigureAwait(false);
            var allowed = found.Where(use => funds.ContainsKey(use.LedgerBookId)).ToArray();
            truncated |= allowed.Length > MaxItemsPerSource;
            var shown = allowed.Take(MaxItemsPerSource).ToArray();
            items.AddRange(shown.Select(use => new SecurityRevisionUsageItemDto(Kinds.AccountingEventProjection,
                string.Create(CultureInfo.InvariantCulture, $"{use.EventId:D}:{use.EventVersion}:{use.SpineVersion}"),
                $"{use.EventKind} event", AtStartOfDay(use.EffectiveDate), use.Stage, use.PostedJournalEntryId)));
            var journals = shown.Where(use => use.PostedJournalEntryId.HasValue)
                .GroupBy(use => use.PostedJournalEntryId!.Value).ToDictionary(group => group.Key, group => group.First());
            items.AddRange(journals.Select(pair => new SecurityRevisionUsageItemDto(Kinds.JournalEntry, pair.Key.ToString("D"),
                $"Journal for {pair.Value.EventKind} event", AtStartOfDay(pair.Value.EffectiveDate), "Posted", pair.Key)));
            // Always stated, so its presence says nothing about whether such records exist.
            gaps.Add(new(Kinds.AccountingEventProjection, "Only accessible ledger books in your tenant and company are included."));
            traced = journals.ToDictionary(pair => pair.Key, pair => funds[pair.Value.LedgerBookId]);
        }

        Task ReadReportsAsync()
        {
            if (reports is null || access.ReportAccess is not { } reportAccess)
            {
                gaps.Add(new(Kinds.CertifiedReport, reports is null
                    ? "This host keeps no report packs." : "Your role cannot read reports, so report use is not shown."));
            }
            else if (traced is null)
            {
                gaps.Add(new(Kinds.CertifiedReport,
                    "Certified reports are traced through the accounting records, which were not read, so report use is not shown."));
            }
            else
            {
                var found = traced.GroupBy(pair => pair.Value, StringComparer.OrdinalIgnoreCase)
                    .SelectMany(fund =>
                    {
                        var journals = fund.Select(pair => pair.Key).ToHashSet();
                        return ReportPackRunReadService.FilterWorkflowRecords(
                                reports.ListRecordsForSecurityInFund(securityId, fund.Key), reportAccess)
                            .Where(record => record.State is ReportPackWorkflowStateDto.Published or ReportPackWorkflowStateDto.Restated)
                            .Select(record => (Record: record, Journal: CitedJournal(record, journals)));
                    })
                    .Where(match => match.Journal.HasValue)
                    .DistinctBy(match => (match.Record.ReportId, match.Record.Version))
                    .OrderByDescending(match => match.Record.UpdatedAt).Take(MaxItemsPerSource + 1).ToArray();
                truncated |= found.Length > MaxItemsPerSource;
                items.AddRange(found.Take(MaxItemsPerSource).Select(match => new SecurityRevisionUsageItemDto(Kinds.CertifiedReport,
                    string.Create(CultureInfo.InvariantCulture, $"{match.Record.ReportId:D}:{match.Record.Version}"),
                    $"Report for {match.Record.Period}", match.Record.UpdatedAt, match.Record.State.ToString(), match.Journal)));
                gaps.Add(new(Kinds.CertifiedReport,
                    "Certified reports keep the security version only inside a digest. A report is listed only when it is released and cites a journal listed here."));
            }

            return Task.CompletedTask;

            Guid? CitedJournal(ReportPackWorkflowRecordDto record, HashSet<Guid> journals)
                => (record.LineProvenance ?? []).Where(line => ReportPackSecurityLineMatcher.LineReferencesSecurity(line, securityId))
                    .Select(line => Guid.TryParse(line.LedgerEntryId, out var id) && journals.Contains(id) ? id : (Guid?)null)
                    .FirstOrDefault(id => id.HasValue);
        }

        async Task ReadBacktestsAsync()
        {
            if (!access.CanReadStrategies || runs is null)
            {
                gaps.Add(new(Kinds.BacktestRun, runs is null ? "This host keeps no strategy runs."
                    : "Your role cannot read strategies, so backtest use is not shown."));
                return;
            }

            var retained = await runs.QueryVisibleRunsAsync(
                new StrategyRunRepositoryQuery(RunTypes: [RunType.Backtest], Limit: MaxScannedPerSource + 1), access.Scope, ct).ConfigureAwait(false);
            var oversized = 0;
            var unrecorded = 0;
            var found = new List<StrategyRunEntry>();
            foreach (var run in retained.Take(MaxScannedPerSource))
            {
                var coverage = run.Metrics?.EngineMetadata?.InputCoverage;
                if (coverage?.SecurityInputs is { } inputs)
                {
                    if (inputs.Any(input => input.SecurityId == securityId && input.StreamVersion == version
                            || input.CanonicalSecurityId == securityId && input.CanonicalStreamVersion == version))
                        found.Add(run);
                }
                else if (coverage?.OmittedSecurityInputs is not null)
                    oversized++;
                else
                    unrecorded++;
            }

            truncated |= found.Count > MaxItemsPerSource;
            items.AddRange(found.Take(MaxItemsPerSource).Select(run => new SecurityRevisionUsageItemDto(Kinds.BacktestRun, run.RunId,
                $"Backtest of {run.StrategyName}", run.EndedAt ?? run.StartedAt, run.TerminalStatus?.ToString(), null)));
            if (oversized > 0)
                gaps.Add(new(Kinds.BacktestRun, $"{oversized} backtests used too many securities to keep the list; only its digest remains."));
            if (unrecorded > 0)
                gaps.Add(new(Kinds.BacktestRun, $"{unrecorded} backtests recorded no security versions."));
            if (retained.Count > MaxScannedPerSource)
                gaps.Add(new(Kinds.BacktestRun, $"Only the {MaxScannedPerSource} most recent backtests were searched."));
        }

        async Task ReadResearchAsync()
        {
            if (!access.CanReadStrategies || research is null
                || string.IsNullOrWhiteSpace(access.Scope.TenantId) || string.IsNullOrWhiteSpace(access.Scope.CompanyId))
            {
                gaps.Add(new(Kinds.StrategyEvidence, research is null ? "This host keeps no strategy research."
                    : "Your role or company cannot read strategy research, so it is not shown."));
                return;
            }

            var search = await research.FindRevisionUsesAsync(access.Scope.TenantId, access.Scope.CompanyId, securityId, version,
                MaxScannedPerSource, ct).ConfigureAwait(false);
            truncated |= search.Matches.Count > MaxItemsPerSource;
            items.AddRange(search.Matches.Take(MaxItemsPerSource).Select(match => new SecurityRevisionUsageItemDto(Kinds.StrategyEvidence,
                match.EvidenceId, $"Research on strategy {match.DefinitionId}", match.RecordedAt, null, null)));
            if (!search.Complete)
                gaps.Add(new(Kinds.StrategyEvidence, $"Some strategy research was not searched: at most {MaxScannedPerSource} readable records are read."));
            if (search.Unrecorded > 0)
                gaps.Add(new(Kinds.StrategyEvidence, $"{search.Unrecorded} research records did not record which security versions they read."));
        }
    }

    private static DateTimeOffset AtStartOfDay(DateOnly date) => new(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
}
