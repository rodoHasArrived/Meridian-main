using Meridian.Execution.OrderManagement;
using Meridian.Execution.Logging;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Microsoft.Extensions.Logging;


namespace Meridian.Execution;

/// <summary>
/// The kill-switch sweep: cancelling the open book and reporting what actually happened to it.
/// <para>
/// Separated from the main partial because the sweep's correctness argument is about
/// <em>evidence</em> rather than about order flow. The exit criterion says activation cancels open
/// orders; a sweep that reports success by completing establishes only that it ran.
/// </para>
/// </summary>
public sealed partial class OrderManagementSystem
{
    /// <summary>
    /// Additional local authority checks for a manual cancel-all. Parked approvals and
    /// pending replacements can survive an empty open-order list. Expose their owners
    /// for authorization without contacting the broker or withdrawing any approval.
    /// </summary>
    public IReadOnlyList<OrderState> GetPendingCancelAllTargets()
    {
        var targets = _orders.Values.Where(order => GetPendingAmendmentForRecovery(order.OrderId) is not null).ToList();
        foreach (var id in _approvalReservations.SnapshotOrderIds())
        {
            if (_approvalReservations.GetParkedOrder(id) is { } parked)
                targets.Add(ProjectParkedOrder(parked));
        }
        return targets;
    }

    /// <inheritdoc />
    public Task<KillSwitchSweepResult> CancelAllAsync(CancellationToken ct = default) =>
        CancelAllCoreAsync(authority: null, ct);

    /// <inheritdoc />
    /// <remarks>
    /// The kill-switch authority is recorded on every cancellation the sweep makes: tracked orders
    /// (journal and audit), broker-only residue and withdrawn parked escalations (audit). The sweep
    /// itself is audited once with its outcome. Authority never refuses a cancellation.
    /// </remarks>
    public Task<KillSwitchSweepResult> CancelAllAsync(OrderCancelAllCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return CancelAllCoreAsync(command.Authority, ct);
    }

    private async Task<KillSwitchSweepResult> CancelAllCoreAsync(OrderSubmissionAuthority? authority, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var incident = CreateCancelAllIncident(authority);
        await incident.StartAsync().ConfigureAwait(false);
        try
        {
            var sweep = await SweepOpenBookAsync(authority, incident, CancellationToken.None).ConfigureAwait(false);
            if (authority is not null)
                await RecordKillSwitchSweepAsync(sweep, authority).ConfigureAwait(false);
            return await incident.CompleteAsync(sweep).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await incident.InterruptAsync(exception).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<KillSwitchSweepResult> SweepOpenBookAsync(OrderSubmissionAuthority? authority,
        CancelAllIncidentRecorder incident, CancellationToken ct)
    {
        using var operation = _lifecycle.EnterOperation(allowCancellationAfterFailure: true);

        // The sweep deliberately ignores the caller's token from here on, and the parameter is kept
        // only so the interface reads the same as every other async member. A kill switch is owed
        // to the desk, not to the request that asked for it: threading an HTTP token through meant
        // a browser tab closing mid-sweep stopped scheduling the remaining orders and threw out of
        // the loop, leaving the durable breaker open over a book nobody finished cancelling. The
        // same reasoning the risk validator applies to a confirmed breaker trip -- cancellation
        // must not veto a halt already established.
        ct.ThrowIfCancellationRequested();
        var sweepToken = CancellationToken.None;

        // Nothing waits behind netting while the book is swept: every held order routes on its
        // own now, so the settle wait below sees it acknowledged and the sweep can cancel it.
        if (_intentNetting is { } netting)
            await netting.FlushAsync().ConfigureAwait(false);

        // Before the book is read, let the submissions already past the operator-control gate
        // reach their acknowledgement. A breaker trip and a submission race: PlaceOrderAsync
        // consults the controls, then validates, reserves, and dispatches, and an order that
        // passed the gate a moment before the trip could otherwise land at the broker after
        // this sweep had looked and found nothing. Waiting here -- bounded, and only for the
        // dispatches in flight at this instant -- means the snapshot below sees each of them
        // as either acknowledged (and swept) or rejected at the dispatch recheck.
        var unsettledDispatches = await _dispatchRegistry.WaitForCurrentAsync().ConfigureAwait(false);

        // Withdrawal failures are part of the outcome, not a log line. A parked order is absent
        // from the order book below, so an escalation that could not be withdrawn would otherwise
        // leave the sweep reporting an empty book while the escalation stayed releasable -- an
        // order able to route after the halt.
        var failures = new List<KillSwitchSweepFailure>(
            await WithdrawAllParkedEscalationsAsync(sweepToken, authority, incident).ConfigureAwait(false));

        // Include pending cancellations and retained replacements even when their predecessor is
        // terminal. A terminal predecessor does not prove that its possible successor is inactive.
        var sweepTargets = _orders.Values
            .Where(order => OrderStatusFacts.IsWorking(order.Status)
                || GetPendingAmendmentForRecovery(order.OrderId) is not null)
            .ToList();

        // A submission the settle window did not resolve is working as far as this sweep can
        // tell: its dispatch may reach the broker after every cancellation below has been sent.
        // One already registered in the book is swept like any other order and its cancellation
        // result speaks for it; one not yet visible (or already terminal) is named here, because
        // the alternative is a Completed verdict over an order nobody cancelled.
        foreach (var unsettledOrderId in unsettledDispatches)
        {
            if (sweepTargets.Any(target => string.Equals(target.OrderId, unsettledOrderId, StringComparison.Ordinal)))
            {
                continue;
            }

            _orders.TryGetValue(unsettledOrderId, out var unsettledState);
            if (unsettledState is not null && OrderStatusFacts.IsTerminal(unsettledState.Status))
            {
                continue;
            }

            failures.Add(new KillSwitchSweepFailure(
                unsettledOrderId,
                unsettledState?.Symbol,
                "The submission was still awaiting the gateway's acknowledgement when the sweep began; verify it at the broker."));
            await ObserveTrackedCancellationAsync(incident, unsettledOrderId, unsettledState, attempted: false,
                uncertain: true, detail: failures[^1].Reason).ConfigureAwait(false);
        }

        var preSweepFailures = failures.Count;

        // The in-memory dictionary is a claim about the book, not the book. After an OMS restart,
        // for bracket child legs that were never registered, or for orders placed out of band,
        // the broker can hold working orders this process has never heard of — so the sweep also
        // asks the broker for its own open-order book and cancels whatever the in-memory view
        // does not cover. The snapshot is taken before anything is cancelled so it reflects the
        // pre-sweep book, and deduplication is by order id, so an order present in both views is
        // cancelled exactly once, through the tracked path that owns its state.
        var (brokerResidualOrders, brokerCancellationIds, brokerViewError) =
            await _brokerOrderSweep.SnapshotResidualOrdersAsync(sweepTargets, sweepToken).ConfigureAwait(false);

        foreach (var target in sweepTargets)
            await ObserveTrackedCancellationAsync(incident, target.OrderId, target, attempted: false,
                brokerOrderId: brokerCancellationIds.GetValueOrDefault(target.OrderId)).ConfigureAwait(false);
        foreach (var residual in brokerResidualOrders)
            await ObserveBrokerCancellationAsync(incident, residual, attempted: false).ConfigureAwait(false);

        _logger.LogInformation(
            "Cancelling all {Count} working order(s), including any already pending cancellation",
            sweepTargets.Count);

        if (brokerResidualOrders.Count > 0)
        {
            _logger.LogWarning(
                "Cancel-all found {BrokerOnlyCount} broker-side open order(s) the in-memory book does not track; cancelling them directly at the gateway",
                brokerResidualOrders.Count);
        }

        if (sweepTargets.Count == 0 && brokerResidualOrders.Count == 0)
        {
            var emptySweep = failures.Count == 0
                ? KillSwitchSweepResult.Empty
                : KillSwitchSweepResult.From(preSweepFailures, 0, failures);
            return WithBookEvidence(emptySweep, brokerViewError, brokerBookEmpty: true);
        }

        // Collected under a lock rather than through Interlocked counters: the failures carry the
        // detail an operator acts on, and a concurrent List.Add corrupts the list rather than
        // merely losing a count.
        var cancelled = 0;
        var gate = new Lock();
        var confirmedCancellations = new List<ConfirmedCancellation>();
        var parallelOptions = new ParallelOptions
        {
            CancellationToken = sweepToken,
            MaxDegreeOfParallelism = _options.ValidatedCancelAllMaxConcurrency
        };

        await Parallel.ForEachAsync(
            sweepTargets,
            parallelOptions,
            async (order, token) =>
            {
                // A transport error leaves the outcome uncertain. Retain the order for
                // recovery and keep private exception details out of the public receipt.
                KillSwitchSweepFailure? failure;
                var uncertain = false;
                var gatewayOrderId = brokerCancellationIds.TryGetValue(order.OrderId, out var brokerOrderId)
                    ? brokerOrderId
                    : null;
                try
                {
                    var result = await CancelOrderCoreAsync(order.OrderId, token, gatewayOrderId, authority, incident.IncidentId).ConfigureAwait(false);
                    var replacementUnconfirmed = GetPendingAmendmentForRecovery(order.OrderId) is not null;
                    failure = result.Success && !replacementUnconfirmed
                        ? null
                        : new KillSwitchSweepFailure(
                            order.OrderId,
                            order.Symbol,
                            replacementUnconfirmed ? "The retained replacement remains unconfirmed; reconcile successor exposure."
                                : result.ErrorMessage ?? "The gateway did not confirm the cancellation.");
                }
                catch (Exception exception)
                {
                    _logger.LogError(exception, "Cancel-all could not confirm tracked order {OrderId}",
                        LogSanitizer.Sanitize(order.OrderId));
                    failure = new KillSwitchSweepFailure(order.OrderId, order.Symbol, BrokerOrderSweep.UnconfirmedCancellation);
                    uncertain = true;
                }

                await ObserveTrackedCancellationAsync(incident, order.OrderId, order, attempted: true,
                    gatewayOrderId, failure?.Reason, uncertain).ConfigureAwait(false);

                lock (gate)
                {
                    if (failure is { } stillWorking)
                    {
                        failures.Add(stillWorking);
                    }
                    else
                    {
                        cancelled++;
                        var confirmedBrokerOrderId = gatewayOrderId;
                        if (string.IsNullOrWhiteSpace(confirmedBrokerOrderId))
                        {
                            _brokerIdentities.TryGetActiveId(order.OrderId, out confirmedBrokerOrderId);
                        }
                        confirmedCancellations.Add(new ConfirmedCancellation(
                            order.OrderId,
                            confirmedBrokerOrderId));
                    }
                }
            }).ConfigureAwait(false);

        // The broker-side residue is cancelled directly at the gateway: these orders have no
        // tracked state for CancelOrderCoreAsync to find, and skipping them is exactly the
        // dishonesty this sweep exists to prevent — a Completed verdict over a broker book that
        // still has working orders.
        if (brokerResidualOrders.Count > 0)
        {
            await Parallel.ForEachAsync(
                brokerResidualOrders,
                parallelOptions,
                async (order, token) =>
                {
                    var cancellation = await _brokerOrderSweep.CancelResidualOrderWithEvidenceAsync(order, token, authority, incident.IncidentId).ConfigureAwait(false);
                    var failure = cancellation.Failure;
                    await ObserveBrokerCancellationAsync(incident, order, attempted: true, cancellation.Report,
                        failure?.Reason, uncertain: cancellation.Report is null).ConfigureAwait(false);

                    lock (gate)
                    {
                        if (failure is { } stillWorking)
                        {
                            failures.Add(stillWorking);
                        }
                        else
                        {
                            cancelled++;
                            confirmedCancellations.Add(new ConfirmedCancellation(
                                order.ClientOrderId ?? order.OrderId,
                                order.OrderId));
                        }
                    }
                }).ConfigureAwait(false);
        }

        // A cancellation response is not proof that the broker book converged. Re-enumerate the
        // fully paginated working book after every request has settled: rows that survived (or
        // appeared during the sweep) make Completed impossible, and a failed verification makes
        // the broker view explicitly unavailable.
        var (survivingBrokerOrders, convergenceError) =
            await _brokerOrderSweep.SnapshotWorkingOrdersAsync(sweepToken).ConfigureAwait(false);
        var brokerObservedLocalOrders = new HashSet<string>(StringComparer.Ordinal);
        if (convergenceError is not null)
        {
            brokerViewError = convergenceError;
        }
        else
        {
            // A successful final enumeration supersedes an earlier transient listing failure: it
            // establishes the broker's current open book, which is the kill switch's exit criterion.
            brokerViewError = null;
            foreach (var survivor in survivingBrokerOrders)
            {
                var local = sweepTargets.FirstOrDefault(target =>
                    string.Equals(target.OrderId, survivor.ClientOrderId, StringComparison.Ordinal)
                    || brokerCancellationIds.TryGetValue(target.OrderId, out var knownBrokerId)
                        && string.Equals(knownBrokerId, survivor.OrderId, StringComparison.Ordinal));
                if (local is not null)
                {
                    brokerObservedLocalOrders.Add(local.OrderId);
                    await ObserveTrackedCancellationAsync(incident, local.OrderId, local, attempted: true,
                        survivor.OrderId, "Broker convergence still reports a working order.", brokerObservation: survivor).ConfigureAwait(false);
                }
                else
                    await ObserveBrokerCancellationAsync(incident, brokerResidualOrders.FirstOrDefault(order => order.OrderId == survivor.OrderId) ?? survivor,
                        attempted: brokerResidualOrders.Any(order => order.OrderId == survivor.OrderId),
                        detail: "Broker convergence still reports a working order.", verified: survivor).ConfigureAwait(false);
                var confirmedIndex = confirmedCancellations.FindIndex(confirmed =>
                    (confirmed.BrokerOrderId is { Length: > 0 } brokerOrderId
                     && string.Equals(brokerOrderId, survivor.OrderId, StringComparison.Ordinal))
                    || string.Equals(confirmed.LocalOrderId, survivor.ClientOrderId, StringComparison.Ordinal));
                if (confirmedIndex >= 0)
                {
                    confirmedCancellations.RemoveAt(confirmedIndex);
                    cancelled = Math.Max(0, cancelled - 1);
                }

                var failureOrderId = survivor.ClientOrderId is { Length: > 0 } clientOrderId
                    && sweepTargets.Any(target => string.Equals(
                        target.OrderId,
                        clientOrderId,
                        StringComparison.Ordinal))
                        ? clientOrderId
                        : survivor.OrderId;
                if (failures.Any(failure =>
                    string.Equals(failure.OrderId, failureOrderId, StringComparison.Ordinal)
                    || string.Equals(failure.OrderId, survivor.OrderId, StringComparison.Ordinal)
                    || string.Equals(failure.OrderId, survivor.ClientOrderId, StringComparison.Ordinal)))
                {
                    continue;
                }

                failures.Add(new KillSwitchSweepFailure(
                    failureOrderId,
                    survivor.Symbol,
                    $"Broker verification still reports the order as {survivor.Status}."));
            }
        }

        // Cumulative fills can arrive after the cancellation response while broker verification
        // is in flight. Refresh those local observations before retaining completion. Preserve a
        // divergent broker survivor and any earlier uncertainty; an empty listing cannot resolve
        // a lost acknowledgement or a retained successor by itself.
        foreach (var order in sweepTargets)
        {
            if (brokerObservedLocalOrders.Contains(order.OrderId)
                || await incident.GetObservationAsync($"local:{order.OrderId}").ConfigureAwait(false) is not { } prior)
                continue;
            var refreshed = await ObserveTrackedCancellationAsync(incident, order.OrderId, order, prior.CancellationAttempted,
                prior.BrokerOrderId, prior.Detail, uncertain: prior.RequiresReconciliation).ConfigureAwait(false);
            // Unsettled submission outcomes belong to the dedicated handler below, which
            // preserves their dispatch-specific evidence and failure explanation.
            if (refreshed.Disposition != CancelAllOrderDisposition.ConfirmedCancelled
                && !_dispatchRegistry.IsUnsettled(order.OrderId))
            {
                var confirmedIndex = confirmedCancellations.FindIndex(confirmed => confirmed.LocalOrderId == order.OrderId);
                if (confirmedIndex >= 0)
                {
                    confirmedCancellations.RemoveAt(confirmedIndex);
                    cancelled = Math.Max(0, cancelled - 1);
                    if (!failures.Any(failure => failure.OrderId == order.OrderId))
                        failures.Add(new KillSwitchSweepFailure(order.OrderId, order.Symbol,
                            $"Final local observation is {refreshed.Disposition}; the cancellation is not confirmed."));
                }
            }
        }

        // A submission whose gateway call had still not returned by the end of the sweep is
        // working as far as this sweep can tell, whatever its cancellation attempt reported: a
        // cancel acknowledged before the submit settles is not proof the submit cannot land
        // afterwards, and the broker snapshot taken above cannot show an order the broker has
        // not yet accepted. Such an order is reported as still working and never counted as
        // cancelled. One that settled during the sweep is judged by its cancellation result.
        foreach (var unsettledOrderId in unsettledDispatches)
        {
            if (!_dispatchRegistry.IsUnsettled(unsettledOrderId))
            {
                continue;
            }

            _orders.TryGetValue(unsettledOrderId, out var observedUnsettled);
            await ObserveTrackedCancellationAsync(incident, unsettledOrderId, observedUnsettled, attempted: false,
                uncertain: true, detail: "Submission acknowledgement is still outstanding after the sweep.").ConfigureAwait(false);

            var confirmedIndex = confirmedCancellations.FindIndex(confirmed =>
                string.Equals(confirmed.LocalOrderId, unsettledOrderId, StringComparison.Ordinal));
            if (confirmedIndex >= 0)
            {
                confirmedCancellations.RemoveAt(confirmedIndex);
                cancelled = Math.Max(0, cancelled - 1);
            }

            if (failures.Any(failure => string.Equals(failure.OrderId, unsettledOrderId, StringComparison.Ordinal)))
            {
                continue;
            }

            _orders.TryGetValue(unsettledOrderId, out var unsettledState);
            failures.Add(new KillSwitchSweepFailure(
                unsettledOrderId,
                unsettledState?.Symbol,
                "The submission was still awaiting the gateway's acknowledgement when the sweep finished; a cancellation sent before the submission settles is not proof it cannot land. Verify it at the broker."));
        }

        var sweep = KillSwitchSweepResult.From(
            sweepTargets.Count + brokerResidualOrders.Count + preSweepFailures,
            cancelled,
            failures);

        sweep = WithBookEvidence(sweep, brokerViewError, survivingBrokerOrders.Count == 0);

        if (sweep.RequiresOperatorAction)
        {
            _logger.LogError(
                "Kill-switch cancel-all did not establish an empty book: {Cancelled} of {Requested} cancelled, {StillWorking} still working, broker view unavailable: {BrokerViewUnavailable}, broker listing uncertified: {BrokerListingUncertified}",
                sweep.Cancelled,
                sweep.Requested,
                sweep.StillWorking.Count,
                sweep.BrokerViewUnavailable,
                sweep.BrokerListingUncertified);
        }

        return sweep;
    }

    // Some adapters return an empty collection for missing broker data, or a single page.
    // Sweep every order they report, but only a complete snapshot can verify convergence.
    private KillSwitchSweepResult WithBookEvidence(KillSwitchSweepResult sweep, string? error, bool brokerBookEmpty)
        => sweep with
        {
            BrokerViewUnavailable = error is not null,
            BrokerViewError = error,
            BrokerVerified = _gateway is ICompleteOpenOrderBookGateway && error is null && brokerBookEmpty
                && sweep.Outcome == KillSwitchSweepOutcome.Completed && sweep.StillWorking.Count == 0,
            LocalBookOnly = _gateway is PaperTradingGateway,
            // Only a brokerage listing can be incomplete: a gateway with no broker-side book has
            // no listing to doubt, and a failed read is already reported as BrokerViewUnavailable.
            BrokerListingUncertified = error is null
                && _gateway is IBrokerageGateway and not ICompleteOpenOrderBookGateway
        };

    private readonly record struct ConfirmedCancellation(string LocalOrderId, string? BrokerOrderId);

    /// <summary>
    /// One audit record per attributed sweep: who or what invoked the kill switch, under which
    /// correlation, and what the sweep achieved. Evidence, not control flow: a failed write is
    /// logged and never changes the sweep's reported outcome.
    /// </summary>
    private async Task RecordKillSwitchSweepAsync(KillSwitchSweepResult sweep, OrderSubmissionAuthority authority)
    {
        if (_auditTrail is null)
        {
            return;
        }

        try
        {
            await _auditTrail.RecordCancelAllEvidenceAsync(new ExecutionAuditEntry(
                AuditId: Guid.NewGuid().ToString("N"),
                Category: "Order",
                Action: "KillSwitchSweep",
                Outcome: sweep.Outcome.ToString(),
                OccurredAt: DateTimeOffset.UtcNow,
                Actor: authority.Actor,
                BrokerName: _gateway.GatewayId,
                CorrelationId: authority.CorrelationId,
                Message: sweep.Describe(),
                Metadata: OrderAuditMetadata.WithCommandAuthority(
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["requested"] = sweep.Requested.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["cancelled"] = sweep.Cancelled.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["stillWorking"] = sweep.StillWorking.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["brokerViewUnavailable"] = sweep.BrokerViewUnavailable ? "true" : "false",
                        ["brokerVerified"] = sweep.BrokerVerified ? "true" : "false"
                    },
                    authority))).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Kill-switch sweep by {Actor} ({CorrelationId}) finished as {Outcome} but its audit record could not be retained",
                // Both can originate in a request (the operator identity, the circuit-breaker
                // request's correlation id), so they are sanitized before reaching the log.
                LogSanitizer.Sanitize(authority.Actor),
                LogSanitizer.Sanitize(authority.CorrelationId),
                sweep.Outcome);
        }
    }

    /// <summary>
    /// Withdraws every parked governed escalation, returning the ones that could not be withdrawn.
    /// <para>
    /// A parked order holds no broker order, so it never appears in the swept book — but its
    /// escalation can still be released, which would route an order after the halt. The failures
    /// are returned rather than logged so the sweep's outcome can carry them.
    /// </para>
    /// </summary>
    private async Task<IReadOnlyList<KillSwitchSweepFailure>> WithdrawAllParkedEscalationsAsync(
        CancellationToken ct,
        OrderSubmissionAuthority? authority,
        CancelAllIncidentRecorder incident)
    {
        var parkedOrderIds = _approvalReservations.SnapshotOrderIds();
        if (parkedOrderIds.Length == 0)
        {
            return [];
        }

        _logger.LogInformation(
            "Cancel-all is withdrawing {ParkedCount} parked escalation(s)",
            parkedOrderIds.Length);

        List<KillSwitchSweepFailure>? failures = null;
        foreach (var parkedOrderId in parkedOrderIds)
        {
            if (_approvalReservations.GetParkedOrder(parkedOrderId) is not { } parked)
                continue;

            var parkedState = ProjectParkedOrder(parked);
            await ObserveTrackedCancellationAsync(incident, parkedState.OrderId, parkedState, attempted: false,
                detail: "Withdrawal of the parked escalation has not completed.").ConfigureAwait(false);
            OrderResult withdrawn;
            try
            {
                withdrawn = await CancelParkedOrderAsync(parked, ct, authority, incident.IncidentId).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Cancel-all could not withdraw the parked escalation for {OrderId}",
                    LogSanitizer.Sanitize(parkedState.OrderId));
                (failures ??= []).Add(new KillSwitchSweepFailure(
                    parkedState.OrderId,
                    parkedState.Symbol,
                    "The governed escalation could not be withdrawn. Verify its approval and order status before retrying."));
                await ObserveTrackedCancellationAsync(incident, parkedState.OrderId, parkedState, attempted: true,
                    uncertain: true, detail: failures[^1].Reason).ConfigureAwait(false);
                continue;
            }

            await ObserveTrackedCancellationAsync(incident, parkedState.OrderId, parkedState, attempted: true,
                detail: withdrawn.ErrorMessage, withdrawn: withdrawn.Success,
                uncertain: !withdrawn.Success).ConfigureAwait(false);

            if (!withdrawn.Success)
            {
                _logger.LogError(
                    "Cancel-all could not confirm withdrawal of the governed escalation for order {OrderId}",
                    LogSanitizer.Sanitize(parkedState.OrderId));

                (failures ??= []).Add(new KillSwitchSweepFailure(
                    parkedState.OrderId,
                    parkedState.Symbol,
                    withdrawn.ErrorMessage ?? "Withdrawal of the governed escalation was not confirmed."));
            }
        }

        return failures ?? (IReadOnlyList<KillSwitchSweepFailure>)[];
    }

    /// <summary>
    /// Absolute quantity already working in orders that would reduce this symbol's position for
    /// this fund account.
    /// <para>
    /// Feeds the close-only exception's admission arithmetic, so it counts what is <em>committed</em>
    /// rather than what has settled: an order resting at the broker will reduce the position
    /// whether or not it has filled yet, and ignoring it lets two closes that each fit the position
    /// together cross through it.
    /// </para>
    /// </summary>
    private decimal ResolveWorkingReductionQuantity(string symbol, Guid? fundAccountId)
    {
        if (_portfolioState?.Positions.TryGetValue(symbol, out var position) != true)
        {
            return 0m;
        }

        // The same fund-owned quantity the admission check measures, not the netted aggregate. A
        // fund can hold the opposite sign to the book: with fund A long 100 and fund B short 10 the
        // aggregate is long 90, so taking the side from it would look for B's reductions among
        // sells while B reduces by buying — leaving its working buy-to-close uncounted and letting
        // a second buy cross B through flat into a long.
        var held = Services.ExecutionOperatorControlService.ResolveOwnedQuantity(position!, fundAccountId);
        if (held == 0m)
        {
            return 0m;
        }

        var reducingSide = held > 0m ? OrderSide.Sell : OrderSide.Buy;

        return _orders.Values
            .Where(static order => OrderStatusFacts.IsWorking(order.Status))
            .Where(order => string.Equals(order.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
            .Where(order => order.Side == reducingSide)
            .Where(order => fundAccountId is null || order.FundAccountId == fundAccountId)
            // Remaining, not requested: a partially filled close has already moved the
            // position by its filled part, and that part is in the settled quantity above.
            // Counting the whole order would double-count the fill and refuse a legitimate
            // close of what is left.
            .Sum(order => Math.Abs(order.Quantity - order.FilledQuantity));
    }
}
