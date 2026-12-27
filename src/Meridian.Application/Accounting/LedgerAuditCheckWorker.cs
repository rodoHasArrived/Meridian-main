using Meridian.Contracts.Ledger;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.Accounting;

/// <summary>
/// Runs the full ledger audit checks that postings rely on: at the configured interval, and early
/// once enough new journals were posted. A period change or an on-demand check counts too, because
/// every check retains its result in the ledger database.
/// </summary>
/// <remarks>
/// The checks cover the whole installation and read no tenant's data for anyone, so this runs under
/// every tenant posture. Hosts that share a database can both start a check that is due; that costs
/// a second scan and changes nothing.
/// </remarks>
public sealed class LedgerAuditCheckWorker(
    ILedgerAuditCheckStore store,
    LedgerAuditCheckSchedule schedule,
    ILogger<LedgerAuditCheckWorker> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private LedgerAuditCheckProgress? _progress;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                var ran = await TryRunDueCheckAsync(stoppingToken).ConfigureAwait(false);
                await Task.Delay(ran ? PollInterval : RetryInterval, _time, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Runs a check when one is due. False when the ledger could not be checked.</summary>
    internal async Task<bool> TryRunDueCheckAsync(CancellationToken ct)
    {
        try
        {
            var progress = _progress = await store.GetLedgerAuditCheckProgressAsync(ct).ConfigureAwait(false);
            if (schedule.GetDueTrigger(progress, _time.GetUtcNow()) is not { } trigger)
                return true;

            var result = await store.RunLedgerAuditCheckAsync(trigger, requestedBy: null, ct).ConfigureAwait(false);
            if (result.Succeeded)
                logger.LogInformation("Full ledger audit check {CheckId} passed over {ChainedEvents} audit events ({Trigger}).",
                    result.CheckId, result.ChainedEvents, result.Trigger);
            else
                logger.LogCritical("Full ledger audit check {CheckId} failed, so new postings are blocked: {FailureKind} at audit event {FailedSequence}. {Detail}",
                    result.CheckId, result.FailureKind, result.FailedSequence, result.Detail);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Postings continue: a check that could not run found nothing wrong.
            if (_progress is { } known && schedule.IsOverdue(known.Latest, _time.GetUtcNow()))
                logger.LogError(ex, "The full ledger audit check could not run and is overdue. The latest one started at {LatestStartedAtUtc}.",
                    known.Latest?.StartedAtUtc);
            else
                logger.LogWarning(ex, "The full ledger audit check could not run and will be retried.");
            return false;
        }
    }
}
