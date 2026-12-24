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

/// <summary>Decision-trace retention for the run: resolving the strategy's trace source, linking traced orders to the ids the OMS used, and flushing records to the run's trace store.</summary>
internal sealed partial class LiveStrategyRunSession
{
    /// <summary>
    /// The decision trace a run's strategy records, looking through the live adapter and a
    /// restored pause; null when the strategy records none.
    /// </summary>
    internal static IStrategyDecisionTraceSource? ResolveDecisionTraceSource(ILiveStrategy strategy) => strategy switch
    {
        RestoredPausedLiveStrategy restored => ResolveDecisionTraceSource(restored.Inner),
        BacktestStrategyLiveAdapter adapter => adapter.DecisionTraceSource,
        IStrategyDecisionTraceSource source => source,
        _ => null
    };

    /// <summary>
    /// The OMS identities this run gives a strategy order: the client order id it submits under
    /// and, for a run that submits governed paper intents, the intent id (the strategy order id).
    /// </summary>
    internal (string ClientOrderId, Guid? IntentId) OrderLinkFor(Guid orderId) =>
        ($"{_clientOrderIdPrefix}{orderId:N}", _paperOrders is null ? null : orderId);

    /// <summary>
    /// Opens the capture of the strategy's decision trace, continuing what earlier activations of
    /// the run retained. Only a strategy that records decisions, on a host with a trace store, has one.
    /// </summary>
    private async Task OpenDecisionTracesAsync(CancellationToken ct)
    {
        if (_decisionTraceStore is null || _decisionTraceSource is null)
            return;

        try
        {
            _decisionTraces = await StrategyDecisionTraceCapture.OpenAsync(
                _decisionTraceStore, _run.RunId, id => OrderLinkFor(id), ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The trace explains decisions; it does not authorize or account for any. A run whose
            // trace history cannot be opened trades on without one rather than stopping with
            // positions open, and says so.
            _logger.LogWarning(ex,
                "Run {RunId} could not open its decision trace history; decisions of this activation are not retained.",
                _run.RunId);
        }
    }

    /// <summary>
    /// Retains decisions the strategy recorded since the last flush. Called after every strategy
    /// callback that can decide, so a crash loses at most the callback in hand. Not cancellable:
    /// the decision has already been taken. Never throws: the trace explains decisions and does
    /// not authorize or account for any, so no trace failure faults the run or skips its teardown.
    /// </summary>
    /// <remarks>
    /// A storage failure (<see cref="IOException"/>, <see cref="UnauthorizedAccessException"/>) is
    /// logged once and the same decisions are retried on the next flush. Any other failure (a
    /// record that cannot be serialized, a trace source that throws) would recur on every retry,
    /// so the capture is abandoned: a truncation marker naming the failure is appended when
    /// possible and nothing later is retained for this activation.
    /// </remarks>
    private async Task FlushDecisionTracesAsync()
    {
        if (_decisionTraces is not { } capture || _decisionTraceSource is null)
            return;

        try
        {
            await capture.CaptureAsync(_decisionTraceSource, CancellationToken.None).ConfigureAwait(false);
            _reportedDecisionTraceFailure = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_reportedDecisionTraceFailure)
            {
                _reportedDecisionTraceFailure = true;
                _logger.LogWarning(ex,
                    "Run {RunId} could not retain its latest decision trace lines; they are retried on the next flush.",
                    _run.RunId);
            }
        }
        catch (Exception ex)
        {
            _decisionTraces = null;
            _logger.LogWarning(ex,
                "Run {RunId} stopped retaining its decision trace after an unexpected {ExceptionType}; later decisions of this activation are not retained.",
                _run.RunId,
                ex.GetType().Name);
            try
            {
                await capture.AbandonAsync(
                    $"the host could not retain a decision ({ex.GetType().Name})", CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception markerFailure)
            {
                _logger.LogWarning(markerFailure,
                    "Run {RunId} could not mark its decision trace as stopped; the retained history ends without a marker.",
                    _run.RunId);
            }
        }
    }
}
