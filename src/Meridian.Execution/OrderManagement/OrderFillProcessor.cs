using System.Collections.Concurrent;
using Meridian.Execution.Events;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.FSharp.Trading;
using Meridian.Ledger;
using OrderStatus = Meridian.Execution.Sdk.OrderStatus;
using ExecutionReportDeliveryException = Meridian.Execution.OrderManagementSystem.ExecutionReportDeliveryException;

namespace Meridian.Execution.OrderManagement;

/// <summary>
/// Owns fill progress and exposure until portfolio application, then completes accounting,
/// session history and report delivery in order. Accepted fills are never cancelled mid-handoff.
/// </summary>
internal sealed class OrderFillProcessor(
    OrderFillContext context,
    IPortfolioState? portfolioState,
    PaperSessionPersistenceService? sessionPersistence,
    AccountingHandoffCoordinator accounting,
    ExecutionReportHub executionReports,
    OrderExecutionAudit audit,
    ILogger logger,
    OrderIntentJournal? paperIntentJournal = null)
{
    private readonly OrderFillContext _context = context;
    private readonly IPortfolioState? _portfolioState = portfolioState;
    private readonly PaperSessionPersistenceService? _sessionPersistence = sessionPersistence;
    private readonly AccountingHandoffCoordinator _accounting = accounting;
    private readonly ExecutionReportHub _executionReports = executionReports;
    private readonly OrderExecutionAudit _audit = audit;
    private readonly ILogger _logger = logger;
    private readonly ConcurrentDictionary<ExecutionReport, FillProcessingProgress> _fillProcessing = new();
    private readonly ConcurrentDictionary<ExecutionReport, int> _pendingFillReservations = new();
    private readonly ConcurrentQueue<ExecutionReport> _completedFillReportOrder = new();
    private const int MaxTrackedFillReports = 4096;

    internal IReadOnlyList<OrderState> GetExposureReservations()
    {
        var reserving = new List<OrderState>();
        // A fill flips the tracked order terminal before OrderFillProcessor.ProcessAsync applies it
        // to the portfolio. Reports whose precise increment is not tracked yet reserve
        // their whole reported fill; once tracked, the increment below supersedes them.
        foreach (var pending in _pendingFillReservations.Keys)
        {
            if (_fillProcessing.ContainsKey(pending) || pending.FilledQuantity <= 0m)
            {
                continue;
            }

            reserving.Add(BuildHandoffReservation(
                pending.ClientOrderId ?? pending.OrderId,
                pending.Symbol,
                pending.Side,
                pending.FilledQuantity,
                pending.FillPrice,
                pending.Timestamp,
                _context.TryGetOrder(pending.ClientOrderId ?? pending.OrderId, out var tracked) ? tracked : null));
        }

        // During that window the exposure exists at the broker but sits in neither book,
        // so surface the un-applied increment as a reservation.
        foreach (var progress in _fillProcessing.Values)
        {
            if (progress.PortfolioApplied)
            {
                continue;
            }

            var increment = progress.FillIncrement;
            if (increment.FilledQuantity <= 0m)
            {
                continue;
            }

            reserving.Add(BuildHandoffReservation(
                increment.ClientOrderId ?? increment.OrderId,
                increment.Symbol,
                increment.Side,
                increment.FilledQuantity,
                increment.FillPrice,
                increment.Timestamp,
                progress.Order));
        }

        return reserving;
    }

    // An acknowledgement and its replay can overlap. One exposure, two independent
    // owners: retiring the duplicate must not uncover the original's handoff.
    internal void ReservePending(ExecutionReport report) =>
        _pendingFillReservations.AddOrUpdate(report, 1, static (_, count) => count + 1);

    internal void ReleasePending(ExecutionReport report)
    {
        while (_pendingFillReservations.TryGetValue(report, out var count))
        {
            if (count == 1
                ? _pendingFillReservations.TryRemove(new KeyValuePair<ExecutionReport, int>(report, count))
                : _pendingFillReservations.TryUpdate(report, count - 1, count))
                return;
        }
    }

    internal HashSet<string> GetIncompleteOrderIds() => _pendingFillReservations.Keys
        .Concat(_fillProcessing.Where(static entry => !entry.Value.IsComplete).Select(static entry => entry.Key))
        .Select(static report => report.ClientOrderId ?? report.OrderId)
        .Where(static id => !string.IsNullOrWhiteSpace(id))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private OrderState BuildHandoffReservation(
        string orderId,
        string symbol,
        OrderSide side,
        decimal filledQuantity,
        decimal? fillPrice,
        DateTimeOffset timestamp,
        OrderState? tracked)
    {
        return new OrderState
        {
            OrderId = orderId,
            Symbol = symbol,
            Side = side,
            Type = OrderType.Market,
            Quantity = filledQuantity,
            LimitPrice = fillPrice,
            Status = OrderStatus.PendingNew,
            CreatedAt = timestamp,
            FundAccountId = tracked?.FundAccountId,
            StrategyId = tracked?.StrategyId,
            RunId = tracked?.RunId,
            ContractMultiplier = tracked?.ContractMultiplier ?? 1m,
            UsesFaceValuePercentageOfPar = tracked?.UsesFaceValuePercentageOfPar ?? false,
            OptionContract = tracked?.OptionContract,
            Legs = tracked?.Legs
        };
    }

    internal async Task ProcessAsync(
        string? sessionId,
        ExecutionReport report,
        decimal previousFilledQuantity,
        OrderState? acceptedOrder,
        ExecutionReport? originalReport = null)
    {
        // A cumulative average can be repriced only on the first attempt. Keep the
        // original report as the reservation and retry key even after that advance.
        var key = originalReport ?? report;
        var orderId = report.ClientOrderId ?? report.OrderId;
        if (!_fillProcessing.TryGetValue(key, out var progress))
        {
            var delta = BrokerOrderRules.Increment(report, previousFilledQuantity, acceptedOrder?.FilledQuantity);
            if (delta.IsNoFill)
                return;

            var fillIncrement = delta.Quantity == report.FilledQuantity
                && delta.ReportType == report.ReportType && delta.Status == report.OrderStatus
                ? report
                : report with
                {
                    FilledQuantity = delta.Quantity,
                    ReportType = delta.ReportType,
                    OrderStatus = delta.Status
                };

            // This is the accepted order's retained admission identity, never an assertion
            // supplied by a gateway or a fresh ticker lookup after execution. Stamp before
            // both the durable session record and the portfolio mutation consume the fill.
            var admittedSecurityId = acceptedOrder?.AccountingSecurityId is { } securityId && securityId != Guid.Empty
                ? securityId : (Guid?)null;
            var admittedRunId = acceptedOrder?.AccountingRunId;
            admittedRunId = string.IsNullOrWhiteSpace(admittedRunId) ? null : admittedRunId.Trim();
            if (fillIncrement.AccountingSecurityId != admittedSecurityId
                || !string.Equals(fillIncrement.AccountingRunId, admittedRunId, StringComparison.Ordinal))
            {
                fillIncrement = fillIncrement with
                {
                    AccountingSecurityId = admittedSecurityId,
                    AccountingRunId = admittedRunId
                };
            }

            // Stamp the gateway-resolved sizing semantics onto the increment itself: the paper
            // book, the accounting event, and the durable session record all consume this one
            // report, and the session record is replayed after a restart without access to
            // the retained order. The flag is not part of the canonical fill identity,
            // so a replayed broker report still resolves to the same FillId.
            if (acceptedOrder is { IsUnadmittedOrder: false, UsesFaceValuePercentageOfPar: true }
                && !fillIncrement.UsesFaceValuePercentageOfPar)
            {
                fillIncrement = fillIncrement with { UsesFaceValuePercentageOfPar = true };
            }

            // Stamp the Security Master identity resolved at admission when the gateway's report
            // does not carry one, so the fill posts to SecurityId-keyed ledger accounts (Security
            // Master review F2). A report that names a different security is not overwritten.
            if (fillIncrement.SecurityId is null
                && acceptedOrder is { IsUnadmittedOrder: false, SecurityId: { } admissionSecurityId })
            {
                fillIncrement = fillIncrement with { SecurityId = admissionSecurityId };
            }

            // Likewise stamp the OMS-resolved contract multiplier when the gateway supplied none
            // (for example an option with no security-master lot convention). Session projection
            // and restart replay apply the persisted report without this context, so without the
            // stamp they would book one contract at 2.50 as $2.50 while the live book moved $250.
            // LotMultiplier is not part of the canonical fill identity either.
            var contractMultiplier = ResolveFillContractMultiplier(acceptedOrder);
            if (!fillIncrement.UsesFaceValuePercentageOfPar
                && fillIncrement.LotMultiplier is null
                && contractMultiplier != 1m)
            {
                fillIncrement = fillIncrement with { LotMultiplier = contractMultiplier };
            }

            // Record the money scale the paper book books this fill at, so a replayed session
            // reproduces it exactly and the accounting event's gross value agrees with the
            // realized P&L the book reports. A fill that adds to or closes an open position
            // takes that position's scale: a session restored from pre-stamp records holds 1x
            // option positions, and they continue at 1x until flat instead of being refused.
            // Only a scale that differs from what an unstamped record would replay or resolve
            // to is stamped, so ordinary 1x reports stay identical to what arrived.
            if (_portfolioState is PaperTradingPortfolio paperBook
                && fillIncrement.BookedMoneyMultiplier is null
                && acceptedOrder is not null)
            {
                // The booking model first, because it decides the money scale. A futures fill
                // settles variation margin unless it continues a position restored from
                // notional-model records, which stays on that model until flat. An unstamped
                // record replays on the notional model, so anything else is stamped.
                if (fillIncrement.BookedVariationMargin is null)
                {
                    var resolvedVariationMargin = PaperTradingPortfolio.ResolveVariationMargin(
                        fillIncrement, fillIncrement.UsesFaceValuePercentageOfPar);
                    var bookedVariationMargin = paperBook.GetOpenVariationMargin(fillIncrement.Symbol) ?? resolvedVariationMargin;
                    if (bookedVariationMargin || resolvedVariationMargin)
                        fillIncrement = fillIncrement with { BookedVariationMargin = bookedVariationMargin };
                }

                var resolvedMoneyMultiplier = PaperTradingPortfolio.ResolveMoneyMultiplier(
                    fillIncrement,
                    contractMultiplier,
                    fillIncrement.UsesFaceValuePercentageOfPar);
                var bookedMultiplier = paperBook.GetOpenMoneyMultiplier(fillIncrement.Symbol) ?? resolvedMoneyMultiplier;
                if (bookedMultiplier != 1m || bookedMultiplier != resolvedMoneyMultiplier)
                    fillIncrement = fillIncrement with { BookedMoneyMultiplier = bookedMultiplier };
            }

            progress = _fillProcessing.GetOrAdd(
                key,
                _ => new FillProcessingProgress(
                    fillIncrement,
                    acceptedOrder,
                    sessionId));
        }

        // A broker-accepted fill may not be abandoned because the caller or report-pump token
        // was cancelled after dequeue. Every post-accept side effect in this funnel is therefore
        // non-cancellable; shutdown awaits the admitted operation/report instead of truncating it.
        await progress.Gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (progress.IsComplete)
                return;

            var fillIncrement = progress.FillIncrement;
            var order = progress.Order;
            sessionId = progress.SessionId;
            var financialAccountId = ResolveFinancialAccountId(order);

            // Gateway-resolved sizing semantics for this order: quantity routed as face value,
            // price quoted as a percentage of par. Stamped onto the increment when its
            // processing state was created, so the paper book, the accounting event, and the
            // durable session record all read the same classification.
            var usesFaceValuePercentageOfPar = fillIncrement.UsesFaceValuePercentageOfPar;

            // Native simulation owns an independent session journal. Confirm this scope before the
            // hosted portfolio or execution subscribers can observe an accepted fill.
            if (!progress.SessionRecorded && progress.IsTrackedOrder && sessionId is not null
                && _portfolioState is PaperTradingPortfolio { UsesCanonicalAccounting: false }
                && _sessionPersistence is { } persistence && persistence.IsNativeDurableSession(sessionId))
            {
                await persistence.RecordFillAsync(sessionId, PaperSessionFillRecord.ComputeCanonicalFillId(fillIncrement),
                    fillIncrement, accountingEvidenceVersion: 0, financialAccountId, CancellationToken.None,
                    order?.StrategyId, order?.RunId).ConfigureAwait(false);
                progress.SessionRecorded = true;
            }

            if (!progress.PortfolioApplied)
            {
                // Only fills for orders this OMS placed may mutate the paper portfolio;
                // stream reports for external/untracked orders are still published below.
                if (_portfolioState is PaperTradingPortfolio paperPortfolio
                    && progress.IsTrackedOrder)
                {
                    // The fill carries which fund owns it and, for a derivative, what one
                    // contract is worth. Without both, the shared execution book reports a
                    // position no fund can be shown to own and an option position measured
                    // as if each contract were a single share.
                    var result = paperPortfolio.ApplyFillWithAccountingEvidence(
                        fillIncrement,
                        ownerAccountId: financialAccountId,
                        contractMultiplier: ResolveFillContractMultiplier(order),
                        usesFaceValuePercentageOfPar: usesFaceValuePercentageOfPar);
                    progress.AccountingEvidence = result.Evidence;
                    progress.MarketDataEvidence = result.MarketDataEvidence;
                    progress.RealizedPnl = result.RealizedPnl;
                    progress.NewCash = result.NewCash;
                }
                else
                {
                    // A read-only/live portfolio supplies no exact lot mutation evidence.
                    // Retain the fill for reconciliation without asserting a zero-basis close.
                    progress.NewCash = _portfolioState?.Cash ?? 0m;
                }
                progress.PortfolioApplied = true;
            }

            if (!progress.TradeEventPublished)
            {
                var isScopedPaper = order?.IntentId is not null;
                // Materialise the deterministic identity even when no accounting publisher is
                // configured. Paper-session durability uses the same FillId as the accounting
                // handoff rather than inventing a second replay identity.
                if (progress.IsTrackedOrder
                    && (isScopedPaper || _accounting.HasPublisher || !string.IsNullOrWhiteSpace(sessionId)))
                {
                    // Created once and reused by every handoff retry. Strategy lineage lets the
                    // ledger attribute the fill's P&L to the strategy and run that placed the order.
                    progress.TradeEvent ??= WithStrategyLineage(order, CreateTradeExecutedEvent(
                        fillIncrement,
                        progress.RealizedPnl,
                        progress.NewCash,
                        financialAccountId,
                        usesFaceValuePercentageOfPar,
                        // The scale the realized P&L was booked at, so GrossValue and RealizedPnl
                        // describe the same money. A paper book records it as the booked stamp
                        // (unstamped means 1x: futures and legacy positions); other portfolios
                        // keep the OMS-resolved contract multiplier.
                        usesFaceValuePercentageOfPar
                            ? 1m
                            : fillIncrement.BookedMoneyMultiplier
                              ?? (_portfolioState is PaperTradingPortfolio
                                  ? 1m
                                  : fillIncrement.LotMultiplier
                                    ?? ResolveFillContractMultiplier(order)))) with
                    {
                        Origin = order is
                        {
                            IsUnadmittedOrder: false, JournalAttemptId: { } attempt,
                            FundAccountId: { } account, AccountingRunId: { } run, StrategyId: { } strategy,
                            AdmittedJournalScope: { } scope
                        } && attempt != Guid.Empty && account != Guid.Empty
                            && (fillIncrement.ClientOrderId ?? fillIncrement.OrderId) == order.OrderId
                            && Guid.TryParse(financialAccountId, out var owner) && owner == account
                            ? new ExecutionFillOrigin(scope, order.OrderId, attempt, account, run, strategy,
                                order.StrategyArtifactId, PaperSessionFillRecord.ComputeCanonicalHash(key),
                                key.Commission, key.Fees)
                            : null,
                        AccountingEvidenceVersion = 1,
                        AccountingEvidence = progress.AccountingEvidence,
                        MarketDataEvidence = progress.MarketDataEvidence ?? fillIncrement.MarketDataEvidence
                    };
                    if (_context.CaptureAccountingSource)
                    {
                        var fees = new List<TradeExecutionFee>();
                        if (_context.SyntheticSource && fillIncrement.Fees is > 0m)
                            fees.Add(new($"{progress.TradeEvent.FillId:D}:paper-fees", "SyntheticModelFee", fillIncrement.Fees.Value, "USD"));
                        if (_context.SyntheticSource && fillIncrement.SlippageCost is > 0m)
                            fees.Add(new($"{progress.TradeEvent.FillId:D}:paper-slippage", "SyntheticSlippageCost", fillIncrement.SlippageCost.Value, "USD"));
                        progress.TradeEvent = progress.TradeEvent with
                        {
                            SourceMode = _context.SyntheticSource ? "Synthetic" : "Live",
                            Fees = fees.Count == 0 ? null : Array.AsReadOnly(fees.ToArray())
                        };
                    }
                }

                if (isScopedPaper)
                {
                    try
                    {
                        if (paperIntentJournal is null)
                            throw new InvalidOperationException("The simulated accounting journal is unavailable.");
                        await paperIntentJournal.RetainFillAsync(progress.TradeEvent!).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        throw new AccountingHandoffException(progress.TradeEvent!, wasRetained: false, ex);
                    }
                }
                else if (_accounting.HasPublisher && progress.IsTrackedOrder)
                {
                    await _accounting.PublishAsync(progress.TradeEvent!).ConfigureAwait(false);
                }

                progress.TradeEventPublished = true;
            }

            if (!progress.SessionRecorded)
            {
                if (string.IsNullOrWhiteSpace(sessionId))
                {
                    progress.SessionRecorded = true;
                }

                try
                {
                    if (!progress.SessionRecorded)
                    {
                        await RecordSessionFillAsync(
                                sessionId,
                                progress.TradeEvent!,
                                fillIncrement,
                                CancellationToken.None)
                            .ConfigureAwait(false);
                        progress.SessionRecorded = true;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogCritical(
                        ex,
                        "Accounting accepted fill {FillId}, but paper-session fill history could not be recorded; fill completion remains unacknowledged and will fail closed",
                        progress.TradeEvent?.FillId);
                    throw;
                }
            }

            await _executionReports.PublishAsync(
                fillIncrement, progress.Delivery, progress.TradeEvent?.FillId).ConfigureAwait(false);

            if (progress.SessionRecorded && progress.Delivery.IsComplete)
            {
                progress.IsComplete = true;
                TrackCompletedFill(key);
            }
        }
        catch (AccountingHandoffException)
        {
            throw;
        }
        catch (ExecutionReportDeliveryException)
        {
            // The subscription already attempted its explicit durable recovery/fail-closed seam.
            // Do not relabel a strategy-delivery failure as an accounting-publisher failure.
            throw;
        }
        catch (Exception ex)
        {
            var evidenceRetained = await _audit.RetainUnresolvedFillAsync(
                    orderId,
                    progress.Order,
                    report,
                    ex)
                .ConfigureAwait(false);
            throw new AccountingHandoffException(orderId ?? report.OrderId, evidenceRetained, ex);
        }
        finally
        {
            progress.Gate.Release();
        }
    }

    private void TrackCompletedFill(ExecutionReport report)
    {
        _completedFillReportOrder.Enqueue(report);
        while (_completedFillReportOrder.Count > MaxTrackedFillReports
            && _completedFillReportOrder.TryDequeue(out var oldest))
        {
            if (_fillProcessing.TryGetValue(oldest, out var progress) && progress.IsComplete)
                _fillProcessing.TryRemove(oldest, out _);
        }
    }

    private static TradeExecutedEvent WithStrategyLineage(OrderState? order, TradeExecutedEvent tradeEvent)
    {
        if (order is null)
            return tradeEvent;

        return tradeEvent with
        {
            StrategyId = string.IsNullOrWhiteSpace(order.StrategyId) ? null : order.StrategyId.Trim(),
            RunId = string.IsNullOrWhiteSpace(order.RunId) ? null : order.RunId.Trim(),
            AccountingRunId = order.AccountingRunId
        };
    }

    private static decimal ResolveFillContractMultiplier(OrderState? order)
        => order is null or { IsUnadmittedOrder: true } or { UseLegacyNewOrderMultiplierFloor: true }
            ? 1m : order.ContractMultiplier;

    private string? ResolveFinancialAccountId(OrderState? order)
        => (order is { IsUnadmittedOrder: false } ? order.FundAccountId?.ToString("D") : null)
            ?? (_context.CaptureAccountingSource && _portfolioState is PaperTradingPortfolio paper ? paper.PrimaryAccountId : null);

    private async Task RecordSessionFillAsync(
        string? sessionId,
        TradeExecutedEvent tradeEvent,
        ExecutionReport report,
        CancellationToken ct)
    {
        if (_sessionPersistence is null || string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        await _sessionPersistence.RecordFillAsync(sessionId, tradeEvent.FillId, report,
            accountingEvidenceVersion: _accounting.HasPublisher && tradeEvent.AccountingEvidenceVersion == 1
                && tradeEvent.AccountingEvidence is not null ? 1 : 0,
            financialAccountId: tradeEvent.FinancialAccountId,
            ct).ConfigureAwait(false);
    }

    private sealed class FillProcessingProgress(
        ExecutionReport fillIncrement,
        OrderState? order,
        string? sessionId)
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public ExecutionReport FillIncrement { get; } = fillIncrement;
        public OrderState? Order { get; } = order;
        public string? SessionId { get; } = sessionId;
        public bool IsTrackedOrder => Order is not null;
        public TradeExecutedEvent? TradeEvent { get; set; }
        public IReadOnlyList<Meridian.Contracts.Operations.MarketDataInputEvidence>? MarketDataEvidence { get; set; }
        public TradeFillAccountingEvidence? AccountingEvidence { get; set; }
        public decimal RealizedPnl { get; set; }
        public decimal NewCash { get; set; }
        public bool PortfolioApplied { get; set; }
        public bool TradeEventPublished { get; set; }
        public bool SessionRecorded { get; set; }
        public ExecutionReportHub.DeliveryCheckpoint Delivery { get; } = new();
        public volatile bool IsComplete;
    }

    private static TradeExecutedEvent CreateTradeExecutedEvent(
        ExecutionReport fillIncrement,
        decimal realizedPnl,
        decimal newCash,
        string? financialAccountId,
        bool usesFaceValuePercentageOfPar,
        decimal contractMultiplier = 1m)
    {
        if (fillIncrement.FillPrice is not { } fillPrice)
        {
            throw new InvalidOperationException(
                $"Fill report '{fillIncrement.OrderId}' for '{fillIncrement.Symbol}' has no execution price.");
        }

        // PaperSessionFillRecord is the one fill identity authority. Paper-session persistence
        // derives the same id, so retries and restart replay share the accounting handoff's
        // idempotency key. Cumulative quantity and account scope are not identity inputs:
        // either would give one broker fill different ids across producer paths or retries.
        var fillId = PaperSessionFillRecord.ComputeCanonicalFillId(fillIncrement);

        return new TradeExecutedEvent(
            fillId,
            fillIncrement.ClientOrderId ?? fillIncrement.OrderId,
            fillIncrement.Symbol,
            fillIncrement.Side,
            fillIncrement.FilledQuantity,
            fillPrice,
            fillIncrement.Commission ?? 0m,
            realizedPnl,
            newCash,
            fillIncrement.Timestamp,
            financialAccountId,
            usesFaceValuePercentageOfPar,
            contractMultiplier,
            fillIncrement.BookedVariationMargin == true)
        {
            BrokerActivityId = string.IsNullOrWhiteSpace(fillIncrement.BrokerActivityId)
                ? null : fillIncrement.BrokerActivityId.Trim()
        };
    }
}
