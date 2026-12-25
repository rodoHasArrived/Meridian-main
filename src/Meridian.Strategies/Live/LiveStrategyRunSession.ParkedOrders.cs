using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;
using Meridian.Execution;
using Meridian.Execution.Live;
using Meridian.Execution.Services;
using Meridian.FSharp.Trading;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using ExecutionSdk = Meridian.Execution.Sdk;
using OrderType = Meridian.Backtesting.Sdk.OrderType;
using TimeInForce = Meridian.Backtesting.Sdk.TimeInForce;
using Meridian.Strategies.Live.Designer;

namespace Meridian.Strategies.Live;

/// <summary>Parked (escalated) orders: retiring declined escalations and withdrawing the rest when the run ends, plus the run-scoped exposure its capital budget reads.</summary>
internal sealed partial class LiveStrategyRunSession
{
    /// <summary>
    /// Drops bookkeeping for parked orders whose governed approval was declined. Only a
    /// released escalation re-enters the report stream; a declined one is terminal and
    /// silent, so without this the run would hold its order mapping for the whole session.
    /// </summary>
    private void RetireDeclinedEscalations()
    {
        if (_parkedClientOrderIds.Count == 0)
        {
            return;
        }

        foreach (var clientOrderId in _parkedClientOrderIds.ToArray())
        {
            if (!_orderManager.WasRiskApprovalDeclined(clientOrderId))
            {
                continue;
            }

            _logger.LogInformation(
                "Run {RunId} order {ClientOrderId} was declined for governed risk approval; retiring its tracking.",
                _run.RunId, clientOrderId);

            if (_ordersByClientId.TryGetValue(clientOrderId, out var order))
            {
                _ordersRefused++;
                NotifyOrderTerminated(order.OrderId, LiveOrderOutcome.ApprovalDeclined);
                ForgetOrder(clientOrderId, order.OrderId);
            }
            else
            {
                _parkedClientOrderIds.Remove(clientOrderId);
            }
        }
    }

    /// <summary>
    /// Cancels orders still awaiting governed approval as the run ends. The run is about to
    /// be removed from the engine, so an approval granted after this point would route an
    /// order for a strategy that is no longer running — and its fills would reach no
    /// session at all. Cancelling withdraws the escalation, which is what makes the
    /// approval unreachable rather than merely unattended.
    /// </summary>
    /// <returns>How many escalations remain actionable because withdrawal failed.</returns>
    private async Task<int> WithdrawParkedOrdersAsync()
    {
        if (_parkedClientOrderIds.Count == 0)
        {
            return 0;
        }

        var unwithdrawn = 0;

        foreach (var clientOrderId in _parkedClientOrderIds.ToArray())
        {
            try
            {
                // Ask before cancelling, not after. An escalation the desk already denied
                // needs no withdrawal, and cancelling one drops its parked reservation on
                // the way to a gateway cancel that fails for an order which never routed —
                // after which the denial is no longer recognizable and an otherwise clean
                // run is recorded Failed.
                if (_orderManager.WasRiskApprovalDeclined(clientOrderId))
                {
                    _parkedClientOrderIds.Remove(clientOrderId);
                    continue;
                }

                var cancelled = await _orderManager
                    .CancelOrderAsync(clientOrderId, CancellationToken.None)
                    .ConfigureAwait(false);
                if (!cancelled.Success)
                {
                    unwithdrawn++;
                    _logger.LogError(
                        "Run {RunId} ended with order {ClientOrderId} parked, and its escalation could not be withdrawn: {Reason}",
                        _run.RunId, clientOrderId, cancelled.ErrorMessage ?? "no reason given");
                    continue;
                }

                _parkedClientOrderIds.Remove(clientOrderId);
                _logger.LogInformation(
                    "Run {RunId} ended; withdrew the governed escalation still holding order {ClientOrderId}.",
                    _run.RunId, clientOrderId);
            }
            catch (Exception ex)
            {
                unwithdrawn++;
                _logger.LogError(ex,
                    "Run {RunId} could not withdraw parked order {ClientOrderId} during teardown.",
                    _run.RunId, clientOrderId);
            }
        }

        // Ids that failed to withdraw stay tracked: they are still actionable, and clearing
        // them would lose the only record that they need resolving.
        return unwithdrawn;
    }

    /// <summary>
    /// The run's own holdings and working orders for its capital budget, or null when the run has
    /// no book of its own fills from a flat start (a recovered or restored run, or a run observing a
    /// scoped account): its holdings are then not the run's alone, or not all known. Thread-safe.
    /// </summary>
    internal Promotions.StrategyRunExposureSnapshot? CaptureExposure()
    {
        if (_context.RunBook is not { } book)
            return null;
        var (holdings, balance) = book.SnapshotBook();
        return new Promotions.StrategyRunExposureSnapshot(holdings, _workingOrders.Values.ToArray()) { Balance = balance };
    }

    /// <summary>
    /// For a run without a book of its own, the holdings it observes (the positions its strategy
    /// trades against) with its own working orders, so a run-scoped limit can still let its exits
    /// through. Null for a run that keeps its own book, or when the holdings cannot be read.
    /// Thread-safe.
    /// </summary>
    internal Promotions.StrategyRunExposureSnapshot? CaptureReductionBasis()
    {
        if (_context.RunBook is not null)
            return null;
        try
        {
            return new Promotions.StrategyRunExposureSnapshot(_context.CaptureObservedHoldings(), _workingOrders.Values.ToArray());
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            // An unreadable account observation classifies nothing: the limit refuses the order.
            return null;
        }
    }
}
