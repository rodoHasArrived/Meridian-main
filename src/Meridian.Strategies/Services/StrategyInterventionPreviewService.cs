using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.FSharp.Trading;
using Meridian.Strategies.Models;

namespace Meridian.Strategies.Services;

/// <summary>What the caller may read in a preview. Counts are always reported.</summary>
/// <param name="CanReadOrder">True when the caller may read this order's row.</param>
/// <param name="CanReadPositions">True when the caller may read position rows.</param>
public sealed record StrategyInterventionReadAccess(Func<OrderState, bool> CanReadOrder, bool CanReadPositions)
{
    public static StrategyInterventionReadAccess Full { get; } = new(static _ => true, true)
    {
        CanReadHeldOrder = static _ => true
    };

    /// <summary>Applies additional batch authorization to eligible rows from the same book used for counts.</summary>
    public Func<IReadOnlyList<OrderState>, Task<IReadOnlyList<OrderState>>>? FilterOrdersAsync { get; init; }

    /// <summary>True when the caller may read this held order's row. Rows are withheld unless granted.</summary>
    public Func<RiskEscalationEntry, bool> CanReadHeldOrder { get; init; } = static _ => false;
}

/// <summary>
/// Describes what pausing or stopping a registered strategy would act on: the lifecycle state the
/// command meets, the open orders and positions it leaves in place, and the authorization it does
/// not withdraw. It reads the same order book the engine checks when a paper run completes, sends
/// no command, and retains nothing.
/// </summary>
public sealed class StrategyInterventionPreviewService(
    StrategyLifecycleManager manager,
    IOrderManager? orders = null,
    PortfolioRegistry? portfolios = null,
    StrategyLiveAuthorizationService? liveAuthorization = null,
    TimeProvider? clock = null,
    Func<string, IReadOnlyCollection<IPosition>?>? paperRunBook = null,
    Func<IReadOnlyList<RiskEscalationEntry>>? heldOrders = null)
{
    /// <summary>Rows returned per preview; the counts cover every order.</summary>
    public const int MaxOrderRows = 50;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>
    /// Reads the positions of the paper session a governed paper run opened for itself, or null
    /// when the run has no active session of its own.
    /// </summary>
    public static Func<string, IReadOnlyCollection<IPosition>?> PaperRunBookFrom(PaperSessionPersistenceService sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        return runId => sessions
            .GetActivePortfolio(PaperSessionPersistenceService.GetStrategyRunSessionId(runId))
            ?.Positions.Values.ToArray();
    }

    /// <summary>Returns null when the strategy is not registered.</summary>
    /// <exception cref="ArgumentException">The action is neither pause nor stop.</exception>
    public async Task<StrategyInterventionPreviewDto?> PreviewAsync(
        string strategyId,
        string action,
        StrategyInterventionReadAccess access,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(strategyId);
        ArgumentNullException.ThrowIfNull(access);
        if (action is not (StrategyInterventionTokens.ActionPause or StrategyInterventionTokens.ActionStop))
        {
            throw new ArgumentException("The action must be 'pause' or 'stop'.", nameof(action));
        }

        if (await manager.GetControlSnapshotAsync(strategyId, ct).ConfigureAwait(false) is not { } control)
        {
            return null;
        }

        var isPause = action == StrategyInterventionTokens.ActionPause;
        var status = control.Status.ToString();
        var transition = isPause
            ? StrategyLifecycleInterop.EvaluatePause(status, control.FaultReason ?? string.Empty)
            : StrategyLifecycleInterop.EvaluateStop(status, control.FaultReason ?? string.Empty);

        // The run a command acts on: the engine session's run while one is bound, otherwise the
        // run last retained for the registration, and only while that run has not ended.
        var run = control.CurrentRun is { EndedAt: null } current &&
                  (control.SessionRunId is null || control.SessionRunId == current.RunId)
            ? current
            : null;

        // A stop is accepted whenever an engine session is bound, before the transition rule is
        // consulted (StrategyLifecycleManager.StopCoreAsync), so that an activating run can be
        // stopped. Only a stop with no session, and every pause, rests on the transition rule.
        var sessionOwnsStop = !isPause && control.SessionActive;
        string? refusal = null;
        if (!sessionOwnsStop && !transition.IsValid)
        {
            refusal = transition.Reason;
        }
        else if (isPause && run is null)
        {
            refusal = "The strategy has no open run to pause.";
        }

        var warnings = new List<string>();
        var workingOrders = await ReadWorkingOrdersAsync(strategyId, run, access).ConfigureAwait(false);
        var approvalQueue = ReadApprovalQueue(strategyId, run, access);
        var runPortfolio = ReadRunPortfolio(run);
        var positions = ReadPositions(run, runPortfolio.Positions, runPortfolio.OwnsPaperSession, access);
        var authorization = await ReadAuthorizationAsync(run, ct).ConfigureAwait(false);

        if (run is null)
        {
            warnings.Add(
                "No open run is bound to this strategy, so orders and positions cannot be attributed to it.");
        }

        if (approvalQueue.OtherRunCount is > 0)
        {
            warnings.Add(
                $"{approvalQueue.OtherRunCount} order(s) held for risk approval name this strategy but not its current run. " +
                "This command is not tied to them.");
        }

        if (workingOrders.OtherRunCount is > 0)
        {
            warnings.Add(
                $"{workingOrders.OtherRunCount} open order(s) name this strategy but not its current run. " +
                "This command is not tied to them.");
        }

        return new StrategyInterventionPreviewDto(
            strategyId,
            action,
            _clock.GetUtcNow(),
            status,
            run?.RunId,
            run?.RunType.ToString(),
            CommandAccepted: refusal is null,
            CommandRefusal: refusal,
            workingOrders,
            positions,
            authorization,
            BuildEffects(isPause, control.SessionActive, runPortfolio.OwnsPaperSession, workingOrders, approvalQueue, positions, authorization),
            warnings)
        {
            ApprovalQueue = approvalQueue
        };
    }

    /// <summary>
    /// The risk gate's unresolved entries for the current run, one per order. An entry belongs to
    /// the run only when it carries the run's identifier: the risk gate records the strategy
    /// identifier in its place when an order arrives without one, and such an entry is counted as
    /// another run's. An order escalated more than once has several entries and is counted once.
    /// </summary>
    private StrategyInterventionApprovalQueueDto ReadApprovalQueue(
        string strategyId,
        StrategyRunEntry? run,
        StrategyInterventionReadAccess access)
    {
        if (heldOrders is null)
        {
            return new(StrategyInterventionTokens.Unavailable, null, null, null, null, null, null, [],
                "The approval queue is not active, so orders waiting for risk approval could not be read.");
        }

        IReadOnlyList<RiskEscalationEntry> held;
        try
        {
            held = heldOrders();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new(StrategyInterventionTokens.Unavailable, null, null, null, null, null, null, [],
                "The approval queue could not report its held orders.");
        }

        // Only entries that can still send an order: waiting for a decision, or approved and not yet sent.
        var unresolved = held
            .Where(static entry => entry.Status is RiskEscalationStatus.PendingApproval or RiskEscalationStatus.Approved)
            .ToArray();
        static string OrderKey(RiskEscalationEntry entry) =>
            string.IsNullOrWhiteSpace(entry.Request.ClientOrderId) ? $"entry:{entry.EscalationId}" : $"order:{entry.Request.ClientOrderId}";
        var otherRun = unresolved
            .Where(entry => string.Equals(entry.Request.StrategyId, strategyId, StringComparison.Ordinal) &&
                            (run is null || !string.Equals(entry.RunId, run.RunId, StringComparison.Ordinal)))
            .Select(OrderKey).Distinct(StringComparer.Ordinal).Count();
        if (run is null)
        {
            return new(StrategyInterventionTokens.Unavailable, null, null, null, null, null, otherRun, [],
                "No open run is bound to this strategy, so no held order can be attributed to it.");
        }

        // One row per order: its latest entry, with the furthest state any of its entries has reached.
        var attributed = unresolved
            .Where(entry => string.Equals(entry.RunId, run.RunId, StringComparison.Ordinal))
            .GroupBy(OrderKey, StringComparer.Ordinal)
            .Select(static group =>
            {
                var entries = group.OrderBy(static entry => entry.ParkedAt)
                    .ThenBy(static entry => entry.EscalationId, StringComparer.Ordinal).ToArray();
                var status = entries.Any(static entry => entry.ReleaseInFlight) ? "BeingSent"
                    : entries.Any(static entry => entry.Status == RiskEscalationStatus.Approved) ? nameof(RiskEscalationStatus.Approved)
                    : nameof(RiskEscalationStatus.PendingApproval);
                return (Entries: entries, Latest: entries[^1], Status: status);
            })
            .OrderBy(static order => order.Entries[0].ParkedAt)
            .ThenBy(static order => order.Entries[0].EscalationId, StringComparer.Ordinal)
            .ToArray();
        // A row is readable only when every entry of the order is.
        var readable = attributed.Where(order => order.Entries.All(access.CanReadHeldOrder)).ToArray();
        var rows = readable.Take(MaxOrderRows).Select(static order => new StrategyInterventionHeldOrderDto(
            order.Latest.Request.ClientOrderId,
            order.Latest.Request.Symbol,
            order.Latest.Request.Side.ToString(),
            order.Latest.Request.Type.ToString(),
            order.Latest.Request.Quantity,
            order.Latest.Request.LimitPrice,
            order.Status,
            order.Latest.Reason,
            order.Entries[0].ParkedAt)).ToArray();
        var beingSent = attributed.Count(static order => order.Status == "BeingSent");
        var approved = attributed.Count(static order => order.Status == nameof(RiskEscalationStatus.Approved));
        var detail = attributed.Length == 0
            ? "The approval queue holds no order for this run."
            : readable.Length > MaxOrderRows
                ? $"{attributed.Length} order(s) of this run are held for risk approval; the first {MaxOrderRows} are listed."
                : $"{attributed.Length} order(s) of this run are held for risk approval.";
        return new(
            attributed.Length == 0 ? StrategyInterventionTokens.ObservedEmpty : StrategyInterventionTokens.Observed,
            attributed.Length,
            attributed.Length - approved - beingSent,
            approved,
            beingSent,
            attributed.Length - readable.Length,
            otherRun,
            rows,
            detail);
    }

    private async Task<StrategyInterventionWorkingOrdersDto> ReadWorkingOrdersAsync(
        string strategyId,
        StrategyRunEntry? run,
        StrategyInterventionReadAccess access)
    {
        if (orders is null)
        {
            return new(StrategyInterventionTokens.Unavailable, null, null, null, null, [],
                "The order manager is not active, so open orders could not be read.");
        }

        IReadOnlyList<OrderState> open;
        try
        {
            open = orders.GetOpenOrders();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new(StrategyInterventionTokens.Unavailable, null, null, null, null, [],
                "The order manager could not report its open orders.");
        }

        var otherRun = open.Count(order =>
            string.Equals(order.StrategyId, strategyId, StringComparison.Ordinal) &&
            (run is null || !string.Equals(order.RunId, run.RunId, StringComparison.Ordinal)));
        if (run is null)
        {
            return new(StrategyInterventionTokens.Unavailable, null, null, null, otherRun, [],
                "No open run is bound to this strategy, so no order can be attributed to it.");
        }

        var attributed = open
            .Where(order => string.Equals(order.RunId, run.RunId, StringComparison.Ordinal))
            .OrderBy(static order => order.CreatedAt)
            .ThenBy(static order => order.OrderId, StringComparer.Ordinal)
            .ToArray();
        IReadOnlyList<OrderState> readable = attributed.Where(access.CanReadOrder).ToArray();
        if (readable.Count > 0 && access.FilterOrdersAsync is { } filter)
            readable = await filter(readable).ConfigureAwait(false);

        var rows = readable.Take(MaxOrderRows).Select(static order => new StrategyInterventionOrderDto(
            order.OrderId,
            order.Symbol,
            order.Side.ToString(),
            order.Type.ToString(),
            order.Quantity,
            order.FilledQuantity,
            OrderQuantities.Unfilled(order.Quantity, order.FilledQuantity),
            order.LimitPrice,
            order.StopPrice,
            order.Status.ToString(),
            order.CreatedAt)).ToArray();

        var detail = attributed.Length == 0
            ? "The order manager holds no open order for this run."
            : readable.Count > MaxOrderRows
                ? $"{attributed.Length} open order(s) for this run; the first {MaxOrderRows} are listed."
                : $"{attributed.Length} open order(s) for this run.";
        return new(
            attributed.Length == 0 ? StrategyInterventionTokens.ObservedEmpty : StrategyInterventionTokens.Observed,
            attributed.Length,
            attributed.Count(static order => order.FilledQuantity > 0m),
            attributed.Length - readable.Count,
            otherRun,
            rows,
            detail);
    }

    /// <summary>
    /// The run's own book. A governed paper run keeps its positions in the paper session opened
    /// for that run; other runs register a portfolio with the engine's registry.
    /// </summary>
    private (IReadOnlyCollection<IPosition>? Positions, bool OwnsPaperSession) ReadRunPortfolio(StrategyRunEntry? run)
    {
        if (run is null)
        {
            return (null, false);
        }

        if (run.RunType == RunType.Paper && paperRunBook is not null)
        {
            try
            {
                if (paperRunBook(run.RunId) is { } sessionBook)
                {
                    return (sessionBook, true);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The session store is closing or unreadable: fall through to the registry.
            }
        }

        return portfolios?.TryGet(run.RunId) is { } portfolio
            ? (portfolio.Positions.Values.ToArray(), false)
            : (null, false);
    }

    private static StrategyInterventionPositionsDto ReadPositions(
        StrategyRunEntry? run,
        IReadOnlyCollection<IPosition>? book,
        bool ownsPaperSession,
        StrategyInterventionReadAccess access)
    {
        // Outside a run-owned paper session the engine registers the account book under the run,
        // and that book can also hold positions from other activity on the account.
        var source = ownsPaperSession
            ? "The run's paper session"
            : "The book registered for this run, which can be shared with other activity on the account,";
        if (run is null)
        {
            return new(StrategyInterventionTokens.Unavailable, null, false, [],
                "No open run is bound to this strategy, so no portfolio can be attributed to it.");
        }

        if (book is null)
        {
            return new(StrategyInterventionTokens.Unavailable, null, false, [],
                "No portfolio is registered for this run on this host. Its positions are unknown, not flat.");
        }

        var held = book
            .Where(static position => position.ExactQuantity != 0m)
            .OrderBy(static position => position.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (held.Length == 0)
        {
            return new(StrategyInterventionTokens.ObservedEmpty, 0, false, [],
                $"{source} holds no open position.");
        }

        return new(
            StrategyInterventionTokens.Observed,
            held.Length,
            RowsWithheld: !access.CanReadPositions,
            access.CanReadPositions
                ? held.Select(static position => new StrategyInterventionPositionDto(position.Symbol, position.ExactQuantity)).ToArray()
                : [],
            $"{source} holds {held.Length} open position(s).");
    }

    private async Task<StrategyInterventionAuthorizationDto> ReadAuthorizationAsync(
        StrategyRunEntry? run,
        CancellationToken ct)
    {
        if (run is not { RunType: RunType.Live })
        {
            return new(StrategyInterventionTokens.NotApplicable,
                "Live authorization applies only to a live run.");
        }

        if (liveAuthorization is null)
        {
            return new(StrategyInterventionTokens.Unavailable,
                "The live authorization service is not active, so the retained authorization could not be read.");
        }

        try
        {
            var retained = await liveAuthorization.CheckRunAsync(run, ct).ConfigureAwait(false);
            return new(retained.State, retained.Reason ?? "The live authorization retained for this run is in force.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new(StrategyInterventionTokens.Unavailable,
                "The retained live authorization could not be read.");
        }
    }

    private static IReadOnlyList<StrategyInterventionEffectDto> BuildEffects(
        bool isPause,
        bool sessionActive,
        bool ownsPaperSession,
        StrategyInterventionWorkingOrdersDto workingOrders,
        StrategyInterventionApprovalQueueDto approvalQueue,
        StrategyInterventionPositionsDto positions,
        StrategyInterventionAuthorizationDto authorization)
    {
        var effects = new List<StrategyInterventionEffectDto>();
        var heldPhrase = approvalQueue.State switch
        {
            // With no open run the queue was read, but nothing in it can be tied to a run.
            StrategyInterventionTokens.Unavailable when approvalQueue.OtherRunCount is not null =>
                "orders waiting for risk approval (none can be tied to an open run; check the approval queue)",
            StrategyInterventionTokens.Unavailable => "orders waiting for risk approval (the approval queue could not be read; check it)",
            StrategyInterventionTokens.ObservedEmpty => "orders waiting for risk approval (none is held for this run now)",
            _ => $"the {approvalQueue.Count} order(s) of this run held for risk approval"
        };
        var open = workingOrders.Count;
        var orderPhrase = workingOrders.State switch
        {
            StrategyInterventionTokens.Unavailable => "any open order (the open orders could not be read)",
            StrategyInterventionTokens.ObservedEmpty => "any open order (none is open now)",
            _ => $"the {open} open order(s)"
        };
        var positionPhrase = positions.State switch
        {
            StrategyInterventionTokens.Unavailable => "any open position (positions could not be read)",
            StrategyInterventionTokens.ObservedEmpty => "any position (none is open now)",
            _ => $"the {positions.Count} open position(s)"
        };

        // What an engine session guarantees is stated only while one is bound. Without a session
        // the manager calls the strategy's own pause or stop, and nothing here can vouch for it.
        if (isPause)
        {
            effects.Add(sessionActive
                ? new("strategy-stops-deciding", StrategyInterventionTokens.EffectWill,
                    "The engine stops passing market events to the strategy, so it creates no new orders until an operator resumes it.")
                : new("strategy-asked-to-pause", StrategyInterventionTokens.EffectWill,
                    "The strategy is asked to pause. No engine session is bound to it, so whether it stops creating orders depends on the strategy."));
            if (sessionActive)
            {
                effects.Add(new("fills-still-processed", StrategyInterventionTokens.EffectWill,
                    "Fills for orders already sent are still received and applied to the run."));
            }

            effects.Add(new("orders-not-cancelled", StrategyInterventionTokens.EffectWillNot,
                $"Pausing does not cancel {orderPhrase}. They can still fill while the strategy is paused."));
            effects.Add(new("approval-queue-not-withdrawn", StrategyInterventionTokens.EffectWillNot,
                $"Pausing does not withdraw {heldPhrase}. They stay in the approval queue, and an approval given while the strategy is paused may still send them."));
        }
        else
        {
            effects.Add(new("run-ends", StrategyInterventionTokens.EffectWill,
                "The run is closed to new orders and ends. It cannot be resumed; a later start is a new run."));
            if (sessionActive)
            {
                effects.Add(new("approval-queue-withdrawn", StrategyInterventionTokens.EffectWill,
                    $"The engine attempts to withdraw {heldPhrase}, so a later approval cannot send them. " +
                    "It withdraws the ones this engine session itself recorded; one held before the host last restarted, or submitted outside the session, stays in the queue. " +
                    "An order already being sent cannot be withdrawn. A withdrawal that fails is reported in the stop result."));
            }
            else
            {
                effects.Add(new("approval-queue-not-withdrawn", StrategyInterventionTokens.EffectWillNot,
                    $"No engine session is bound to this strategy, so stopping does not withdraw {heldPhrase}."));
            }

            effects.Add(new("orders-not-cancelled", StrategyInterventionTokens.EffectWillNot,
                $"Stopping does not cancel {orderPhrase}. Cancel them separately."));
            if (ownsPaperSession && open is > 0)
            {
                // LiveStrategyRunSession refuses to reconcile a run-owned paper session that still
                // has open orders, and records the completion as failed.
                effects.Add(new("paper-completion-needs-no-working-orders", StrategyInterventionTokens.EffectBlocks,
                    $"A paper run that owns its paper session is not recorded as completed while it has open orders. With {open} still open, " +
                    "the stop ends in a failed completion that needs reconciliation. Cancel them first."));
            }
        }

        effects.Add(new("positions-not-closed", StrategyInterventionTokens.EffectWillNot,
            $"{(isPause ? "Pausing" : "Stopping")} does not close {positionPhrase}. No liquidation order is created."));
        if (authorization.State != StrategyInterventionTokens.NotApplicable)
        {
            effects.Add(new("authorization-not-withdrawn", StrategyInterventionTokens.EffectWillNot,
                $"{(isPause ? "Pausing" : "Stopping")} does not withdraw the live authorization (now: {authorization.State}). " +
                "Revoke it separately if the strategy must lose permission to trade."));
        }

        return effects;
    }
}
