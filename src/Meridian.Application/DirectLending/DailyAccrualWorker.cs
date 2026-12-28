using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Workstation;
using Meridian.FSharp.Ledger;
using Meridian.Storage.DirectLending;
using Meridian.Storage.Ledger;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.DirectLending;

/// <summary>
/// Background service that posts daily interest and commitment-fee accruals for all active loans.
/// Runs once per day at the UTC midnight boundary, or immediately on startup if the current day
/// has not yet been processed. Each batch catches up every missing accrual date since the loan's
/// last accrual, in strict date order, so worker downtime or a temporarily blocked accounting
/// period does not silently under-accrue interest.
/// For loans whose terms carry the opt-in servicing schedules, each date runs in a fixed order:
/// apply the due scheduled rate reset, post the accrual, then capitalize PIK on a capitalization
/// date. A missing index fixing stops that loan's catch-up and raises an operator work item (fail
/// closed) instead of accruing at a stale or zero rate.
/// </summary>
public sealed class DailyAccrualWorker : BackgroundService
{
    /// <summary>
    /// Defensive upper bound on how many missed accrual dates a single batch will catch up per
    /// loan. A larger backlog is truncated (loudly) and the remainder resumes on the next cycle,
    /// so a very stale loan still converges without an unbounded burst of postings.
    /// </summary>
    internal const int MaxCatchUpDays = 366;

    private readonly IDirectLendingOperationsStore _operationsStore;
    private readonly IDirectLendingQueryService _queryService;
    private readonly IDirectLendingCommandService _commandService;
    private readonly ILedgerJournalStore? _ledgerJournalStore;
    private readonly IOperatorInboxService? _operatorInbox;
    private readonly ILogger<DailyAccrualWorker> _logger;

    public DailyAccrualWorker(
        IDirectLendingOperationsStore operationsStore,
        IDirectLendingQueryService queryService,
        IDirectLendingCommandService commandService,
        ILogger<DailyAccrualWorker> logger,
        ILedgerJournalStore? ledgerJournalStore = null,
        IOperatorInboxService? operatorInbox = null)
    {
        _operationsStore = operationsStore;
        _queryService = queryService;
        _commandService = commandService;
        _ledgerJournalStore = ledgerJournalStore;
        _operatorInbox = operatorInbox;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("DailyAccrualWorker started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow);

            try
            {
                await RunAccrualBatchAsync(today, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "DailyAccrualWorker batch for {Date} encountered an unhandled error.", today);
            }

            await WaitUntilNextRunAsync(stoppingToken).ConfigureAwait(false);
        }

        _logger.LogInformation("DailyAccrualWorker stopped.");
    }

    internal async Task RunAccrualBatchAsync(DateOnly accrualDate, CancellationToken ct)
    {
        var loanIds = await _operationsStore.GetLoanIdsAsync(ct).ConfigureAwait(false);

        if (loanIds.Count == 0)
        {
            _logger.LogDebug("DailyAccrualWorker: no loans found, skipping batch for {Date}.", accrualDate);
            return;
        }

        _logger.LogInformation(
            "DailyAccrualWorker: starting accrual batch for {Date}, {LoanCount} loans to evaluate.",
            accrualDate, loanIds.Count);

        int posted = 0, skipped = 0, failed = 0;

        foreach (var loanId in loanIds)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            try
            {
                var servicing = await _queryService.GetServicingStateAsync(loanId, ct).ConfigureAwait(false);
                if (servicing is null || servicing.Status != LoanStatus.Active)
                {
                    skipped++;
                    continue;
                }

                if (servicing.LastAccrualDate >= accrualDate)
                {
                    skipped++;
                    continue;
                }

                // Catch up every missing date from the day after the last accrual through today,
                // in order. Without an accrual baseline there is no gap to reconstruct, so only
                // today is posted.
                var startDate = servicing.LastAccrualDate is { } lastAccrualDate
                    ? lastAccrualDate.AddDays(1)
                    : accrualDate;

                // The full aggregate carries the opt-in schedule terms; the projections do not need to.
                var aggregate = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
                var terms = aggregate?.Contract.CurrentTerms;
                var currentServicing = aggregate?.Servicing;
                var hasSchedules = terms is not null && currentServicing is not null
                    && (terms.RateResetSchedule is not null || terms.PikCapitalization is not null);

                var endDate = accrualDate;
                if (terms?.AccrualFormulaVersion == 2)
                {
                    if (startDate < terms.OriginationDate)
                        startDate = terms.OriginationDate;
                    // Maturity settles the last PIK balance but does not accrue another day.
                    if (endDate >= terms.MaturityDate)
                        endDate = terms.PikCapitalization is null ? terms.MaturityDate.AddDays(-1) : terms.MaturityDate;
                    if (startDate > endDate)
                    {
                        skipped++;
                        continue;
                    }
                }
                var gapDays = endDate.DayNumber - startDate.DayNumber + 1;
                if (gapDays > MaxCatchUpDays)
                {
                    endDate = startDate.AddDays(MaxCatchUpDays - 1);
                    _logger.LogWarning(
                        "DailyAccrualWorker: loan {LoanId} has {GapDays} unaccrued days from {StartDate} through {AccrualDate}, exceeding the {MaxCatchUpDays}-day catch-up bound; truncating this cycle at {TruncatedEndDate} and resuming the remainder next cycle.",
                        loanId, gapDays, startDate, accrualDate, MaxCatchUpDays, endDate);
                }
                else if (gapDays > 1)
                {
                    _logger.LogInformation(
                        "DailyAccrualWorker: loan {LoanId} is missing {GapDays} accrual days; catching up from {StartDate} through {EndDate} in order.",
                        loanId, gapDays, startDate, endDate);
                }

                for (var date = startDate; date <= endDate; date = date.AddDays(1))
                {
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    var postingCheck = await CheckPostingDateAsync(loanId, date, ct).ConfigureAwait(false);
                    if (postingCheck is not null && !string.Equals(postingCheck, "Allowed", StringComparison.Ordinal))
                    {
                        await RoutePeriodBlockedAsync(loanId, date, postingCheck, ct).ConfigureAwait(false);
                        failed++;

                        // Accruals must post in strict date order, so stop this loan's catch-up at
                        // the first blocked date. LastAccrualDate stays un-advanced and the same
                        // date is retried on the next cycle once the period reopens.
                        break;
                    }

                    if (terms?.AccrualFormulaVersion != 2 || date < terms.MaturityDate)
                    {
                        // Scheduled reset first, so the day accrues at the rate that governs it.
                        if (hasSchedules &&
                            DirectLendingServicingScheduleSupport.DueResetDate(terms!, currentServicing!, date) is { } dueResetDate)
                        {
                            var resetResult = await _commandService.ApplyScheduledRateResetAsync(
                                loanId,
                                new ApplyScheduledRateResetRequest(dueResetDate),
                                ct: ct).ConfigureAwait(false);
                            if (!resetResult.IsSuccess)
                            {
                                if (resetResult.Error?.Code == DirectLendingErrorCode.FixingMissing)
                                {
                                    await RouteFixingMissingAsync(loanId, dueResetDate, resetResult.Error.Message, ct).ConfigureAwait(false);
                                }
                                else
                                {
                                    _logger.LogWarning(
                                        "DailyAccrualWorker: scheduled rate reset {ResetDate} rejected for loan {LoanId}: {Error}; halting catch-up for this loan until the next cycle.",
                                        dueResetDate, loanId, resetResult.Error?.Message);
                                }

                                failed++;
                                break;
                            }

                            currentServicing = resetResult.Value;
                        }

                        var result = await _commandService.PostDailyAccrualAsync(
                            loanId,
                            new PostDailyAccrualRequest(date),
                            ct: ct).ConfigureAwait(false);

                        if (result.IsSuccess)
                        {
                            posted++;
                        }
                        else
                        {
                            _logger.LogWarning(
                                "DailyAccrualWorker: accrual rejected for loan {LoanId} on {Date}: {Error}; halting catch-up for this loan until the next cycle.",
                                loanId, date, result.Error?.Message);
                            failed++;
                            break;
                        }
                    }

                    // Capitalize after the day's accrual, so capitalized PIK compounds from tomorrow.
                    if (hasSchedules && DirectLendingServicingScheduleSupport.IsCapitalizationDue(terms!, currentServicing!, date))
                    {
                        var capitalizationResult = await _commandService.CapitalizePikAsync(
                            loanId,
                            new CapitalizePikRequest(date),
                            ct: ct).ConfigureAwait(false);
                        if (!capitalizationResult.IsSuccess)
                        {
                            _logger.LogWarning(
                                "DailyAccrualWorker: PIK capitalization rejected for loan {LoanId} on {Date}: {Error}; halting catch-up for this loan until the next cycle.",
                                loanId, date, capitalizationResult.Error?.Message);
                            failed++;
                            break;
                        }

                        currentServicing = capitalizationResult.Value;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "DailyAccrualWorker: unhandled error posting accrual for loan {LoanId} on {Date}.",
                    loanId, accrualDate);
                failed++;
            }
        }

        _logger.LogInformation(
            "DailyAccrualWorker: batch complete for {Date} — posted={Posted}, skipped={Skipped}, failed={Failed}.",
            accrualDate, posted, skipped, failed);
    }

    private async Task<string?> CheckPostingDateAsync(Guid loanId, DateOnly accrualDate, CancellationToken ct)
    {
        if (_ledgerJournalStore is null)
        {
            return null;
        }

        var aggregateEntries = await _ledgerJournalStore.GetByAggregateAsync(loanId, ct).ConfigureAwait(false);
        var latestAggregatePeriodId = aggregateEntries
            .OrderByDescending(static entry => entry.GlobalSequence)
            .Select(static entry => (Guid?)entry.PeriodId)
            .FirstOrDefault();

        if (!latestAggregatePeriodId.HasValue)
        {
            return null;
        }

        var scopedPeriod = await _ledgerJournalStore.GetPeriodAsync(latestAggregatePeriodId.Value, ct).ConfigureAwait(false);
        if (scopedPeriod?.LedgerBookId is not Guid ledgerBookId)
        {
            return null;
        }

        var periods = await _ledgerJournalStore.ListPeriodsAsync(ledgerBookId: ledgerBookId, ct: ct).ConfigureAwait(false);
        var periodDtos = periods.Select(static period => new AccountingPeriodDto(
            period.PeriodId,
            period.FiscalYear,
            period.PeriodNo,
            period.Label,
            period.StartDate,
            period.EndDate,
            period.Status,
            period.OpenedAt,
            period.ClosedAt.HasValue
                ? Microsoft.FSharp.Core.FSharpOption<DateTimeOffset>.Some(period.ClosedAt.Value)
                : null)).ToArray();

        return LedgerInterop.CheckPostingDate(accrualDate, isAdjustment: false, periodDtos);
    }

    private async Task RoutePeriodBlockedAsync(Guid loanId, DateOnly accrualDate, string reason, CancellationToken ct)
    {
        _logger.LogWarning(
            "DailyAccrualWorker: accrual blocked for loan {LoanId} on {Date}: {Reason}",
            loanId,
            accrualDate,
            reason);

        if (_operatorInbox is null)
        {
            return;
        }

        var workItem = new OperatorWorkItemDto(
            WorkItemId: $"direct-lending-period-blocked:{loanId:D}:{accrualDate:yyyyMMdd}",
            Kind: OperatorWorkItemKindDto.LedgerPeriodClose,
            Label: "Direct lending accrual blocked by accounting period",
            Detail: $"Loan {loanId:D} could not post accrual for {accrualDate:yyyy-MM-dd}: {reason}.",
            Tone: OperatorWorkItemToneDto.Warning,
            CreatedAt: DateTimeOffset.UtcNow,
            RunId: loanId.ToString("D"),
            AuditReference: $"period-blocked:{accrualDate:yyyyMMdd}",
            Workspace: "Accounting",
            TargetRoute: "/accounting/reconciliation",
            TargetPageTag: "FundReconciliation",
            Scope: "DirectLendingAccrual");

        await _operatorInbox.UpsertItemAsync(workItem, ct).ConfigureAwait(false);
    }

    private async Task RouteFixingMissingAsync(Guid loanId, DateOnly resetDate, string reason, CancellationToken ct)
    {
        _logger.LogWarning(
            "DailyAccrualWorker: accrual blocked for loan {LoanId}: scheduled reset {ResetDate} has no fixing: {Reason}",
            loanId,
            resetDate,
            reason);

        if (_operatorInbox is null)
        {
            return;
        }

        // No dedicated work-item kind exists for a missing benchmark fixing; it is a data-provider
        // coverage gap, so it uses the provider trust-gate lane with its own scope.
        var workItem = new OperatorWorkItemDto(
            WorkItemId: $"direct-lending-fixing-missing:{loanId:D}:{resetDate:yyyyMMdd}",
            Kind: OperatorWorkItemKindDto.ProviderTrustGate,
            Label: "Direct lending accrual blocked by a missing rate fixing",
            Detail: $"Loan {loanId:D} cannot apply its {resetDate:yyyy-MM-dd} rate reset: {reason} Record the fixing via POST /api/loans/index-fixings.",
            Tone: OperatorWorkItemToneDto.Warning,
            CreatedAt: DateTimeOffset.UtcNow,
            RunId: loanId.ToString("D"),
            AuditReference: $"fixing-missing:{resetDate:yyyyMMdd}",
            Workspace: "Data",
            TargetRoute: "/data",
            TargetPageTag: "ProviderHealth",
            Scope: "DirectLendingRateFixing");

        await _operatorInbox.UpsertItemAsync(workItem, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits until the next UTC midnight, so the worker runs once per calendar day.
    /// </summary>
    private static async Task WaitUntilNextRunAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var nextMidnight = now.Date.AddDays(1);
        var delay = nextMidnight - now;
        await Task.Delay(delay, ct).ConfigureAwait(false);
    }
}
