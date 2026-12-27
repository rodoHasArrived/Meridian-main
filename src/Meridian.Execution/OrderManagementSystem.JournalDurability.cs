using Meridian.Execution.Logging;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;

namespace Meridian.Execution;

// Before the broker call an order journals Intent, OpeningCheckpoint and Dispatch. The journal keeps
// them in order, so flushing Dispatch puts all three on disk and the first two need no flush of their
// own. Every other way out of a submission has to flush whatever is still waiting, which is this file.
public sealed partial class OrderManagementSystem
{
    /// <summary>
    /// Whether the intent record can wait for the Dispatch flush. It cannot when something decided
    /// before dispatch depends on finding it after a restart: an operator ticket's client order ID is
    /// claimed by this record, a scoped intent already has a durable case naming the order, and a
    /// release spends its approval during risk validation.
    /// </summary>
    private static bool CanDeferIntent(PreparedOrderAdmission prepared) =>
        prepared.Authority.Origin is not (OrderCommandOrigin.OperatorTicket or OrderCommandOrigin.EscalationRelease)
        && prepared.SafeRequest.IntentId is null
        && prepared.SafeRequest.Metadata?.ContainsKey(RiskEscalationQueueService.ApprovalMetadataKey) != true;

    /// <summary>
    /// Flushes this attempt's waiting records before durable state that names the order is written
    /// elsewhere. A failure stops the submission.
    /// </summary>
    private Task EnsureJournalDurableAsync(Guid? attemptId, CancellationToken ct) =>
        _journal is not null && attemptId is { } attempt ? _journal.EnsureDurableAsync(attempt, ct) : Task.CompletedTask;

    /// <summary>
    /// Runs risk validation so that anything it writes durably about this order, a halt or an approval
    /// request, finds the order's records on disk. The built-in validator asks for the flush only when
    /// it is about to write; for any other the flush comes first, because it cannot ask.
    /// </summary>
    private async Task<RiskValidationResult> ValidateRiskAsync(
        IRiskValidator validator, GatewayResolvedOrder order, Guid? attemptId, CancellationToken ct)
    {
        if (validator is ISubmissionRetainingRiskValidator retaining)
            return await retaining.ValidateResolvedOrderAsync(order, token => EnsureJournalDurableAsync(attemptId, token), ct)
                .ConfigureAwait(false);
        await EnsureJournalDurableAsync(attemptId, ct).ConfigureAwait(false);
        return await validator.ValidateResolvedOrderAsync(order, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Flushes this attempt's waiting records once its outcome is settled. It ignores the caller's
    /// cancellation and never replaces that outcome: if the disk still refuses after one retry, the
    /// OMS closes to new orders instead, as it does for other journal failures.
    /// </summary>
    private async Task CompleteJournalAttemptAsync(string orderId, Guid? attemptId)
    {
        for (var retry = true; ; retry = false)
        {
            try
            {
                await EnsureJournalDurableAsync(attemptId, CancellationToken.None).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (retry)
            {
                // The failed flush abandoned its segment; the next one rebuilds it from memory.
                _logger.LogWarning(ex, "Execution journal flush failed for order {OrderId}; retrying once",
                    LogSanitizer.Sanitize(orderId));
            }
            catch (Exception ex)
            {
                _executionFailureState.MarkJournalFailure(ex,
                    "Execution journal retention failed for an order that was not routed; order admission is halted pending recovery.");
                return;
            }
        }
    }

    /// <summary>
    /// Flushes the waiting records of every submission before a cancel-all incident names any of them.
    /// It covers all of them because a dispatch can be announced to the sweep before its order is in
    /// the book. A failing or slow disk must not hold back the sweep, so this gives up after the same
    /// second an incident write does. Each submission still flushes its own records and handles a failure.
    /// </summary>
    private async Task EnsureJournalDurableBeforeSweepAsync()
    {
        if (_journal is null)
            return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var token = deadline.Token;
        try
        {
            await Task.Run(() => _journal.EnsureAllDurableAsync(token), token).WaitAsync(token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "Execution journal flush before cancel-all did not finish; the sweep continues");
        }
    }

    private readonly struct JournalAttempt(OrderManagementSystem oms, string orderId, Guid? attemptId) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => new(oms.CompleteJournalAttemptAsync(orderId, attemptId));
    }
}
