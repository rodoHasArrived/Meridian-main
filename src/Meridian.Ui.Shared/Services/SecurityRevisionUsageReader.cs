using System.Globalization;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Storage.AssetOperations;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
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
    Func<Guid, Task<string?>> ResolveReadableBookFundAsync);

/// <summary>
/// Lists retained records that recorded one Security Master revision as their input. Every read is
/// bounded and nothing is recalculated. Reads are limited to the caller's tenant, company and permissions,
/// except cash-flow receipts: their store records no owner, so receipts from any company on this host are listed.
/// </summary>
internal sealed class SecurityRevisionUsageReader(
    IAssetAccountingEventProjectionStore? events,
    ISecurityCashFlowReceiptStore? receipts,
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

        // Reports carry no security version of their own: they are found through the journals traced
        // here, which stay null when the accounting records could not be read.
        (HashSet<Guid> Journals, IReadOnlyList<string> Funds)? traced = null;
        await ReadSourceAsync(Kinds.AccountingEventProjection, ReadAccountingAsync).ConfigureAwait(false);
        await ReadSourceAsync(Kinds.CertifiedReport, ReadReportsAsync).ConfigureAwait(false);
        await ReadSourceAsync(Kinds.CashFlowReceipt, ReadReceiptsAsync).ConfigureAwait(false);
        await ReadSourceAsync(Kinds.BacktestRun, ReadBacktestsAsync).ConfigureAwait(false);
        await ReadSourceAsync(Kinds.StrategyEvidence, ReadResearchAsync).ConfigureAwait(false);
        gaps.Add(new(Kinds.TaxLot, "Tax lots do not record the security version they were opened or relieved under."));
        gaps.Add(new(Kinds.JournalLeg,
            "Journal lines record the security but not its version. A journal is listed only when an accounting projection names it."));
        gaps.Add(new(Kinds.PriceReceipt, "Price receipts cannot be searched by security version."));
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

        async Task ReadAccountingAsync()
        {
            if (!access.CanReadLedger)
            {
                gaps.Add(new(Kinds.AccountingEventProjection, "Your role cannot read ledger records, so accounting use is not shown."));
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

            var found = await events.ListBySecurityVersionAsync(securityId, version, funds.Keys.ToArray(), MaxItemsPerSource + 1, ct)
                .ConfigureAwait(false);
            truncated |= found.Count > MaxItemsPerSource;
            var shown = found.Take(MaxItemsPerSource).ToArray();
            items.AddRange(shown.Select(use => new SecurityRevisionUsageItemDto(Kinds.AccountingEventProjection,
                string.Create(CultureInfo.InvariantCulture, $"{use.EventId:D}:{use.EventVersion}:{use.SpineVersion}"),
                $"{use.EventKind} event", AtStartOfDay(use.EffectiveDate), use.Stage, use.PostedJournalEntryId)));
            var journals = shown.Where(use => use.PostedJournalEntryId.HasValue)
                .GroupBy(use => use.PostedJournalEntryId!.Value).ToDictionary(group => group.Key, group => group.First());
            items.AddRange(journals.Select(pair => new SecurityRevisionUsageItemDto(Kinds.JournalEntry, pair.Key.ToString("D"),
                $"Journal for {pair.Value.EventKind} event", AtStartOfDay(pair.Value.EffectiveDate), "Posted", pair.Key)));
            // Always stated, so its presence says nothing about whether such records exist.
            gaps.Add(new(Kinds.AccountingEventProjection, "Only ledger books in your tenant and company are included."));
            traced = (journals.Keys.ToHashSet(), funds.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        }

        Task ReadReportsAsync()
        {
            if (reports is null || access.ReportAccess is not { } reportAccess)
            {
                gaps.Add(new(Kinds.CertifiedReport, reports is null
                    ? "This host keeps no report packs." : "Your role cannot read reports, so report use is not shown."));
            }
            else if (traced is not var (journals, funds))
            {
                gaps.Add(new(Kinds.CertifiedReport,
                    "Certified reports are traced through the accounting records, which were not read, so report use is not shown."));
            }
            else
            {
                var found = funds.SelectMany(fund => ReportPackRunReadService.FilterWorkflowRecords(
                        reports.ListRecordsForSecurityInFund(securityId, fund), reportAccess))
                    .Where(record => record.State is ReportPackWorkflowStateDto.Published or ReportPackWorkflowStateDto.Restated)
                    .Select(record => (Record: record, Journal: CitedJournal(record, journals)))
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

        async Task ReadReceiptsAsync()
        {
            var search = receipts is null ? null
                : await receipts.FindBySecurityVersionAsync(securityId, version, MaxScannedPerSource, ct).ConfigureAwait(false);
            if (search is null)
            {
                gaps.Add(new(Kinds.CashFlowReceipt, "This host's cash-flow receipts cannot be searched."));
                return;
            }

            truncated |= search.Matches.Count > MaxItemsPerSource;
            items.AddRange(search.Matches.Take(MaxItemsPerSource).Select(receipt => new SecurityRevisionUsageItemDto(Kinds.CashFlowReceipt,
                receipt.ContentSha256, $"Cash-flow calculation ({receipt.ModelVersion})", receipt.AsOf, null, null)));
            // Always stated once searched: nothing in a receipt says whose it is.
            gaps.Add(new(Kinds.CashFlowReceipt,
                "Cash-flow receipts do not record which company made them, so those listed can be from any company on this host."));
            if (!search.Complete)
                gaps.Add(new(Kinds.CashFlowReceipt, $"Only the newest {MaxScannedPerSource} readable cash-flow receipts were searched."));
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
