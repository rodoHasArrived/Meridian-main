using System.Collections.Concurrent;
using Meridian.Execution.Logging;
using Meridian.Execution.Sdk;

namespace Meridian.Execution.OrderManagement;

/// <summary>One admitted strategy order eligible for the netting window.</summary>
/// <param name="Request">The admitted gateway request, with the order's own client order id.</param>
/// <param name="RecheckControls">
/// Consults the operator controls again for this order, exactly as the OMS does at dispatch;
/// returns the refusal, or null when the order may still route. Run when the window closes, so a
/// breaker, halt or close-only state that arrived while the order was held still stops it.
/// </param>
internal sealed record IntentNettingMember(string OrderId, string RunId, Guid FundAccountId, OrderRequest Request,
    Func<string?>? RecheckControls = null);

/// <summary>The OMS operations the netting window routes through.</summary>
/// <param name="CheckConnection">
/// The operator's order-connection check a direct dispatch runs last before its gateway call; null
/// when the connection still allows new orders. Its <see cref="OrderConnectionRefusal.Reason"/> is
/// the exact text a direct dispatch refuses with. Consulted once per window, after every other
/// check, so a connection turned off while the orders were held stops all of them unsent.
/// </param>
internal sealed record IntentNettingRoute(
    Func<bool> IsRestricted,
    Func<OrderRequest, CancellationToken, Task<string?>> CheckCombined,
    Func<OrderRequest, CancellationToken, Task<string?>> CheckDispatch,
    Func<OrderRequest, Task<ExecutionReport>> Submit,
    Func<string, Task<ExecutionReport>> CancelByClientOrderId,
    Func<OrderConnectionRefusal?>? CheckConnection = null);

/// <summary>
/// Holds admitted same-side strategy market orders on one fund account for a short window and
/// routes them as one combined order when two or more strategy runs are represented.
/// <para>
/// Every order reaching here has already passed the OMS's full per-run admission (authority, the
/// run's capital budget, operator controls, risk and its reservation) as an order of its own, and
/// is registered under its own id and run attribution. The window changes only how the gateway is
/// asked: the combined order is checked again as one order (structure, sizing, the brokerage
/// notional limit and an observation-only pass of the risk rules) and, if refused, its orders are
/// routed one by one. The operator controls are consulted again for every order when its window
/// closes, and the operator's order-connection setting is consulted last, as on a direct dispatch,
/// before any gateway call. Opposite sides are never crossed, limit orders never enter, orders never span accounts,
/// nothing is held while the account is under the kill switch, and a cancel-all sweep refuses every
/// held order unsent instead of routing it.
/// </para>
/// </summary>
internal sealed class IntentNettingCoordinator
{
    internal const string CombinedOrderPrefix = "mnet-";
    private const int RetainedGroupThreshold = 1_024;
    private const int RetiredBrokerIdCapacity = 4_096;
    private static readonly TimeSpan ShutdownRoutingWait = TimeSpan.FromSeconds(5);

    private readonly Lock _sync = new();
    private readonly Dictionary<WindowKey, Window> _open = [];
    private readonly ConcurrentDictionary<string, NettedOrderGroup> _groupsByCombinedId = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, NettedOrderGroup> _groupsByMember = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, NettedOrderGroup> _groupsByBrokerId = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<NettedOrderGroup> _groupRetention = new();
    private readonly ConcurrentDictionary<string, byte> _retiredBrokerIds = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _retiredBrokerIdOrder = new();
    private readonly ConcurrentDictionary<string, Task> _routing = new(StringComparer.Ordinal);
    private readonly IntentNettingJournal _journal;
    private readonly IntentNettingRoute _route;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _window;
    private readonly decimal? _maxCombinedQuantity;
    private readonly ILogger _logger;
    private bool _shutdown;

    internal IntentNettingCoordinator(IntentNettingOptions options, IntentNettingJournal journal, IntentNettingRoute route,
        TimeProvider clock, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _route = route ?? throw new ArgumentNullException(nameof(route));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _window = options.ValidatedWindow;
        _maxCombinedQuantity = options.MaxCombinedQuantity is > 0m ? options.MaxCombinedQuantity : null;
    }

    internal IntentNettingJournal Journal => _journal;

    /// <summary>Orders currently held in open windows.</summary>
    internal int HeldCount
    {
        get { lock (_sync) return _open.Values.Sum(window => window.Members.Count); }
    }

    /// <summary>
    /// Holds <paramref name="member"/> until its window closes. Returns the gateway acknowledgement
    /// task once its gateway call (combined or its own) has started, or null when the order must
    /// route directly because the account is under the kill switch. Throws
    /// <see cref="BrokerageRequestNotSentException"/> when the order is refused before dispatch.
    /// </summary>
    internal async Task<Task<ExecutionReport>?> EnlistAsync(IntentNettingMember member, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(member);
        if (_route.IsRestricted())
        {
            await RecordQuietlyAsync(() => _journal.RecordBypassedAsync(Disposition(Guid.NewGuid().ToString("N"), member,
                IntentNettingDispositionKinds.Bypassed, member.Request.Quantity, IntentNettingReasonCodes.KillSwitchBypass,
                "The account is under the kill switch, so the order was not held."))).ConfigureAwait(false);
            return null;
        }

        var key = new WindowKey(member.FundAccountId, member.Request.Symbol.ToUpperInvariant(), member.Request.Side,
            member.Request.SecurityId, member.Request.SessionIntent ?? OrderSessionIntent.RegularOnly);
        var held = new HeldOrder(member);
        Window window;
        bool opened;
        lock (_sync)
        {
            if (_shutdown)
                throw NotSent(IntentNettingReasonCodes.Shutdown, "The order manager is stopping; the order was not sent.");
            opened = !_open.TryGetValue(key, out window!) || window.Closed;
            if (opened)
            {
                window = new Window(key, Guid.NewGuid().ToString("N"), Task.Delay(_window, _clock));
                _open[key] = window;
            }

            window.Members.Add(held);
        }

        if (opened)
            _ = CloseWhenDueAsync(window);

        try
        {
            await _journal.RecordWindowedAsync(window.Id, member, _clock.GetUtcNow()).ConfigureAwait(false);
            held.Retained.TrySetResult();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            held.Retained.TrySetException(ex);
        }

        await using (ct.Register(() => Withdraw(window, held)).ConfigureAwait(false))
        {
            return await held.Dispatch.Task.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Refuses every held order unsent. Used by the cancel-all and kill-switch sweep: a held order
    /// has not reached the gateway, and a sweep is a request that nothing further does. Sending it
    /// now would open new exposure in answer to a halt. A reduction the strategy still wants can be
    /// resubmitted; under the kill switch it is then admitted by close-only and never held.
    /// </summary>
    internal async Task FlushAsync()
    {
        List<(string WindowId, HeldOrder Held)> refused = [];
        lock (_sync)
        {
            foreach (var window in _open.Values.Where(window => !window.Closed))
            {
                window.Closed = true;
                refused.AddRange(window.Members.Select(held => (window.Id, held)));
            }

            _open.Clear();
        }

        foreach (var (windowId, held) in refused)
            await RefuseAsync(windowId, held, IntentNettingReasonCodes.SweepRefused,
                "A cancel-all sweep ran while the order was held; it was not sent.").ConfigureAwait(false);
    }

    /// <summary>
    /// Withdraws <paramref name="orderId"/> from its open window and refuses it unsent. Returns
    /// false when the order is not held (its window has closed, or it never entered one).
    /// </summary>
    internal bool TryWithdraw(string orderId, string code, string reason)
    {
        Window? owner = null;
        HeldOrder? withdrawn = null;
        lock (_sync)
        {
            foreach (var window in _open.Values)
            {
                if (window.Closed || window.Members.Find(held => held.Member.OrderId == orderId) is not { } held)
                    continue;
                window.Members.Remove(held);
                (owner, withdrawn) = (window, held);
                break;
            }
        }

        if (owner is null || withdrawn is null)
            return false;
        _ = RefuseAsync(owner.Id, withdrawn, code, reason);
        return true;
    }

    /// <summary>
    /// Forgets that <paramref name="orderId"/> belongs to a combined order. Called when a terminal
    /// client order id is registered again, so the new incarnation is never treated as netted.
    /// </summary>
    internal void ForgetMember(string orderId) => _groupsByMember.TryRemove(orderId, out _);

    /// <summary>True while <paramref name="orderId"/> is still the member of <paramref name="group"/>.</summary>
    internal bool IsCurrentMember(NettedOrderGroup group, string orderId) =>
        _groupsByMember.TryGetValue(orderId, out var current) && ReferenceEquals(current, group);

    /// <summary>
    /// True for a report of a combined order this window no longer tracks: its group was retired
    /// from the bounded index. Such a report must not be adopted as a fill on an untracked order,
    /// because every fill of the combined order was already booked on its members.
    /// </summary>
    internal bool IsRetiredCombinedReport(ExecutionReport report) =>
        report.ClientOrderId?.StartsWith(CombinedOrderPrefix, StringComparison.Ordinal) == true ||
        report.OrderId.StartsWith(CombinedOrderPrefix, StringComparison.Ordinal) ||
        report.GatewayOrderId is { } gatewayId && _retiredBrokerIds.ContainsKey(gatewayId) ||
        _retiredBrokerIds.ContainsKey(report.OrderId);

    /// <summary>Refuses every held order; none of them has been sent.</summary>
    internal async Task ShutdownAsync()
    {
        HeldOrder[] held;
        string[] windowIds;
        lock (_sync)
        {
            _shutdown = true;
            var windows = _open.Values.Where(window => !window.Closed).ToArray();
            foreach (var window in windows)
                window.Closed = true;
            held = windows.SelectMany(window => window.Members).ToArray();
            windowIds = windows.SelectMany(window => window.Members.Select(_ => window.Id)).ToArray();
            _open.Clear();
        }

        for (var i = 0; i < held.Length; i++)
            await RefuseAsync(windowIds[i], held[i], IntentNettingReasonCodes.Shutdown,
                "The order manager stopped while this order was held; it was not sent.").ConfigureAwait(false);

        // A window already past its close is deciding or starting its gateway calls. Let it
        // finish (bounded) so nothing it starts outlives the order manager's own shutdown.
        if (_routing.Values.ToArray() is { Length: > 0 } routing)
        {
            try
            {
                await Task.WhenAll(routing).WaitAsync(ShutdownRoutingWait).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("Stopped waiting for {Count} netting windows still routing at shutdown", routing.Length);
            }
        }
    }

    /// <summary>Records orders held by a previous process in a window that never resolved as refused.</summary>
    internal async Task<int> RefuseInterruptedAsync(CancellationToken ct)
    {
        var interrupted = await _journal.ReadInterruptedAsync(ct).ConfigureAwait(false);
        foreach (var disposition in interrupted)
        {
            await _journal.RecordRefusedAsync(disposition).ConfigureAwait(false);
            _logger.LogWarning(
                "Netting window {WindowId} was interrupted; order {OrderId} for run {RunId} was never sent and is refused ({ReasonCode})",
                disposition.WindowId, LogSanitizer.Sanitize(disposition.OrderId), LogSanitizer.Sanitize(disposition.RunId),
                disposition.ReasonCode);
        }

        return interrupted.Count;
    }

    /// <summary>True while <paramref name="orderId"/> is held in an open window.</summary>
    internal bool IsHeld(string orderId)
    {
        lock (_sync)
            return _open.Values.Any(window => window.Members.Any(held => held.Member.OrderId == orderId));
    }

    internal NettedOrderGroup? FindGroupForMember(string orderId) =>
        _groupsByMember.TryGetValue(orderId, out var group) ? group : null;

    /// <summary>The combined order a gateway report describes, if any.</summary>
    internal NettedOrderGroup? FindGroupForReport(ExecutionReport report)
    {
        if (_groupsByCombinedId.IsEmpty)
            return null;
        if (report.ClientOrderId is { } clientId && _groupsByCombinedId.TryGetValue(clientId, out var byClient))
            return byClient;
        if (_groupsByCombinedId.TryGetValue(report.OrderId, out var byOrder))
            return byOrder;
        if (report.GatewayOrderId is { } gatewayId && _groupsByBrokerId.TryGetValue(gatewayId, out var byGateway))
            return byGateway;
        return _groupsByBrokerId.TryGetValue(report.OrderId, out var byBroker) ? byBroker : null;
    }

    /// <summary>Applies a combined-order report and indexes the broker identity it reveals.</summary>
    internal IReadOnlyDictionary<string, ExecutionReport> Apply(NettedOrderGroup group, ExecutionReport report, bool includeUnchanged)
    {
        var reports = group.Apply(report, includeUnchanged);
        if (group.BrokerOrderId is { } brokerId)
            _groupsByBrokerId.TryAdd(brokerId, group);
        return reports;
    }

    /// <summary>
    /// Cancels a combined order for a kill-switch sweep. Members of one sweep share one request; a
    /// refused or failed cancellation is sent again by the next sweep.
    /// </summary>
    internal Task<ExecutionReport> CancelCombinedAsync(NettedOrderGroup group) =>
        group.CancelOnce(() => _route.CancelByClientOrderId(group.CombinedOrderId));

    private async Task CloseWhenDueAsync(Window window)
    {
        try
        {
            await window.Due.ConfigureAwait(false);
            await CloseAsync(window).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "Netting window {WindowId} failed to close normally", window.Id);
        }
    }

    private async Task CloseAsync(Window window)
    {
        HeldOrder[] members;
        lock (_sync)
        {
            if (window.Closed)
                return;
            window.Closed = true;
            if (_open.TryGetValue(window.Key, out var current) && ReferenceEquals(current, window))
                _open.Remove(window.Key);
            members = [.. window.Members];
        }

        var routing = RouteAsync(window, members);
        _routing[window.Id] = routing;
        try
        {
            await routing.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Reached only before any dispatch: every gateway call below is guarded.
            _logger.LogError(ex, "Netting window {WindowId} could not be routed; its held orders are refused unsent", window.Id);
            foreach (var held in members.Where(held => !held.Dispatch.Task.IsCompleted))
                await RefuseAsync(window.Id, held, IntentNettingReasonCodes.JournalUnavailable,
                    "The netting window could not record its routing plan; the order was not sent.").ConfigureAwait(false);
        }
        finally
        {
            _routing.TryRemove(window.Id, out _);
        }
    }

    private async Task RouteAsync(Window window, HeldOrder[] members)
    {
        await Task.Yield();
        var retained = new List<HeldOrder>(members.Length);
        foreach (var held in members)
        {
            try
            {
                await held.Retained.Task.ConfigureAwait(false);
                retained.Add(held);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogError(ex, "Netting window {WindowId} could not retain order {OrderId}", window.Id,
                    LogSanitizer.Sanitize(held.Member.OrderId));
                await RefuseAsync(window.Id, held, IntentNettingReasonCodes.JournalUnavailable,
                    "The order could not be retained in the netting journal; it was not sent.").ConfigureAwait(false);
            }
        }

        // The dispatch-time control recheck the OMS ran happened before the hold. Passing it before
        // the window opened is not permission to reach the gateway after a breaker, halt or
        // close-only state arrived while the order waited, so every order is checked again here.
        var refusedAtDispatch = new List<(HeldOrder Held, string Code, string Reason)>();
        foreach (var held in retained)
        {
            if (RecheckControls(held) is { } controlRefusal)
                refusedAtDispatch.Add((held, IntentNettingReasonCodes.ControlsClosed, controlRefusal));
        }

        retained.RemoveAll(held => refusedAtDispatch.Any(refused => ReferenceEquals(refused.Held, held)));
        var now = _clock.GetUtcNow();
        if (retained.Count == 0)
        {
            await _journal.RecordResolvedAsync(window.Id, [.. refusedAtDispatch.Select(refused => Disposition(window.Id,
                refused.Held.Member, IntentNettingDispositionKinds.Refused, 0m, refused.Code, refused.Reason, now))], now)
                .ConfigureAwait(false);
            foreach (var (held, code, reason) in refusedAtDispatch)
                held.Dispatch.TrySetException(NotSent(code, reason));
            return;
        }

        var restricted = _route.IsRestricted();
        var runs = retained.Select(held => held.Member.RunId).Distinct(StringComparer.Ordinal).Count();
        var combinedId = CombinedOrderPrefix + window.Id;
        var combined = retained[0].Member.Request with
        {
            Quantity = retained.Sum(held => held.Member.Request.Quantity),
            ClientOrderId = combinedId,
            StrategyId = null,
            IntentId = null,
            Metadata = null,
            DecisionReference = null,
            StrategyDecision = null,
            SizingExplanation = null
        };

        string? individualCode = null;
        string? individualReason = null;
        if (restricted)
            (individualCode, individualReason) = (IntentNettingReasonCodes.KillSwitchFlush,
                "The kill switch tripped while the order was held; the operator controls still admit it, so it was routed on its own.");
        else if (runs < 2)
            (individualCode, individualReason) = (IntentNettingReasonCodes.SingleRunWindow,
                "No other strategy run placed an order in this symbol and side on the account within the window.");
        else if (_maxCombinedQuantity is { } cap && combined.Quantity > cap)
            (individualCode, individualReason) = (IntentNettingReasonCodes.CombinedOrderRefused,
                $"The combined quantity exceeds the netting cap of {cap}.");
        else if (await CheckCombinedGuardedAsync(combined).ConfigureAwait(false) is { } refusal)
            (individualCode, individualReason) = (IntentNettingReasonCodes.CombinedOrderRefused, refusal);

        var dispositions = new List<IntentNettingDisposition>(retained.Count);
        var routeCombined = individualCode is null;
        if (routeCombined)
        {
            if (await _route.CheckDispatch(combined, CancellationToken.None).ConfigureAwait(false) is { } marketRefusal)
            {
                refusedAtDispatch.AddRange(retained.Select(held =>
                    (held, IntentNettingReasonCodes.DispatchCheckRefused, marketRefusal)));
                routeCombined = false;
            }
            else
            {
                dispositions.AddRange(retained.Select(held => Disposition(window.Id, held.Member,
                    IntentNettingDispositionKinds.Aggregated, held.Member.Request.Quantity, null, null, now) with
                {
                    CombinedOrderId = combinedId,
                    CombinedQuantity = combined.Quantity
                }));
            }
        }
        else
        {
            foreach (var held in retained)
            {
                if (await _route.CheckDispatch(held.Member.Request, CancellationToken.None).ConfigureAwait(false)
                        is { } marketRefusal)
                    refusedAtDispatch.Add((held, IntentNettingReasonCodes.DispatchCheckRefused, marketRefusal));
                else
                    dispositions.Add(Disposition(window.Id, held.Member, IntentNettingDispositionKinds.RoutedIndividually,
                        held.Member.Request.Quantity, individualCode, individualReason, now));
            }
        }

        // Last, as on a direct dispatch: a connection the operator turned off at any earlier point,
        // including while the orders were held, stops every order still routable here, unsent.
        var connectionRefused = new HashSet<HeldOrder>(ReferenceEqualityComparer.Instance);
        if (CheckConnectionGuarded() is { } connection)
        {
            foreach (var held in retained.Where(held => !refusedAtDispatch.Any(refused => ReferenceEquals(refused.Held, held))))
            {
                refusedAtDispatch.Add((held, connection.ReasonCode, connection.Reason));
                connectionRefused.Add(held);
            }

            dispositions.Clear();
            routeCombined = false;
        }

        dispositions.AddRange(refusedAtDispatch.Select(refused => Disposition(window.Id, refused.Held.Member,
            IntentNettingDispositionKinds.Refused, 0m, refused.Code, refused.Reason, now)));

        // Write-ahead: the plan is durable before any order reaches the gateway.
        await _journal.RecordResolvedAsync(window.Id, dispositions, now).ConfigureAwait(false);

        foreach (var (held, code, reason) in refusedAtDispatch)
        {
            // A connection refusal carries the direct dispatch's own message, so the order's
            // refusal reads the same whether or not it waited in a window.
            held.Dispatch.TrySetException(connectionRefused.Contains(held)
                ? new BrokerageRequestNotSentException(reason)
                : NotSent(code, reason));
        }

        if (connectionRefused.Count > 0)
            return;

        if (routeCombined)
        {
            var routed = retained.Where(held => !refusedAtDispatch.Any(refused => ReferenceEquals(refused.Held, held))).ToArray();
            var group = new NettedOrderGroup(window.Id, combinedId,
                routed.Select(held => (held.Member.OrderId, held.Member.Request.Quantity)).ToArray());
            RetireTerminalGroups();
            _groupsByCombinedId[combinedId] = group;
            _groupRetention.Enqueue(group);
            foreach (var held in routed)
                _groupsByMember[held.Member.OrderId] = group;

            var acknowledgements = AcknowledgeAsync(group, SubmitGuarded(combined));
            foreach (var held in routed)
                held.Dispatch.TrySetResult(MemberAcknowledgementAsync(acknowledgements, held.Member.OrderId));
            _logger.LogInformation(
                "Netting window {WindowId} routed {Count} orders from {Runs} runs as combined order {CombinedOrderId} for {Symbol} {Side} {Quantity}",
                window.Id, routed.Length, runs, combinedId, LogSanitizer.Sanitize(combined.Symbol), combined.Side, combined.Quantity);
            return;
        }

        foreach (var held in retained.Where(held => !refusedAtDispatch.Any(refused => ReferenceEquals(refused.Held, held))))
            held.Dispatch.TrySetResult(SubmitGuarded(held.Member.Request));
    }

    private string? RecheckControls(HeldOrder held)
    {
        try
        {
            return held.Member.RecheckControls?.Invoke();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "Operator controls could not be consulted again for held order {OrderId}",
                LogSanitizer.Sanitize(held.Member.OrderId));
            return "The operator controls could not be consulted again when the netting window closed.";
        }
    }

    private OrderConnectionRefusal? CheckConnectionGuarded()
    {
        try
        {
            return _route.CheckConnection?.Invoke();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "The order connection could not be consulted when the netting window closed");
            return new OrderConnectionRefusal(IntentNettingReasonCodes.ConnectionUnavailable,
                "The broker connection setting could not be read when the netting window closed; the order was not sent.");
        }
    }

    private async Task<string?> CheckCombinedGuardedAsync(OrderRequest combined)
    {
        try
        {
            return await _route.CheckCombined(combined, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "The combined netting order could not be checked; its orders route on their own");
            return "The combined order could not be checked as one order.";
        }
    }

    private Task<ExecutionReport> SubmitGuarded(OrderRequest request)
    {
        try
        {
            return _route.Submit(request);
        }
        catch (Exception ex)
        {
            return Task.FromException<ExecutionReport>(ex);
        }
    }

    private async Task<IReadOnlyDictionary<string, ExecutionReport>> AcknowledgeAsync(
        NettedOrderGroup group, Task<ExecutionReport> submission)
    {
        var acknowledgement = await submission.ConfigureAwait(false);
        return Apply(group, acknowledgement, includeUnchanged: true);
    }

    /// <summary>
    /// Bounds the combined-order index. Only terminal groups, oldest first, are retired. A late
    /// report for a retired group is recognised by its combined client id prefix or its retained
    /// broker id (bounded) and dropped; see <see cref="IsRetiredCombinedReport"/>.
    /// </summary>
    private void RetireTerminalGroups()
    {
        while (_groupRetention.Count > RetainedGroupThreshold && _groupRetention.TryPeek(out var oldest) && oldest.IsTerminal)
        {
            if (!_groupRetention.TryDequeue(out var retired))
                break;
            _groupsByCombinedId.TryRemove(retired.CombinedOrderId, out _);
            if (retired.BrokerOrderId is { } brokerId)
            {
                _groupsByBrokerId.TryRemove(brokerId, out _);
                if (_retiredBrokerIds.TryAdd(brokerId, 0))
                    _retiredBrokerIdOrder.Enqueue(brokerId);
                while (_retiredBrokerIdOrder.Count > RetiredBrokerIdCapacity && _retiredBrokerIdOrder.TryDequeue(out var expired))
                    _retiredBrokerIds.TryRemove(expired, out _);
            }

            foreach (var orderId in retired.MemberOrderIds)
                _groupsByMember.TryRemove(new KeyValuePair<string, NettedOrderGroup>(orderId, retired));
        }
    }

    private static async Task<ExecutionReport> MemberAcknowledgementAsync(
        Task<IReadOnlyDictionary<string, ExecutionReport>> acknowledgements, string orderId) =>
        (await acknowledgements.ConfigureAwait(false))[orderId];

    private void Withdraw(Window window, HeldOrder held)
    {
        bool withdrawn;
        lock (_sync)
            withdrawn = !window.Closed && window.Members.Remove(held);
        if (withdrawn)
            _ = RefuseAsync(window.Id, held, IntentNettingReasonCodes.Withdrawn,
                "The submitter withdrew the order before its netting window closed; it was not sent.");
    }

    private async Task RefuseAsync(string windowId, HeldOrder held, string code, string reason)
    {
        held.Dispatch.TrySetException(NotSent(code, reason));
        await RecordQuietlyAsync(() => _journal.RecordRefusedAsync(Disposition(windowId, held.Member,
            IntentNettingDispositionKinds.Refused, 0m, code, reason))).ConfigureAwait(false);
    }

    private async Task RecordQuietlyAsync(Func<Task> record)
    {
        try
        {
            await record().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "A netting disposition could not be retained");
        }
    }

    private IntentNettingDisposition Disposition(string windowId, IntentNettingMember member, string kind, decimal routed,
        string? code, string? reason, DateTimeOffset? at = null) => new()
        {
            WindowId = windowId,
            OrderId = member.OrderId,
            RunId = member.RunId,
            FundAccountId = member.FundAccountId,
            Symbol = member.Request.Symbol,
            Side = member.Request.Side,
            RequestedQuantity = member.Request.Quantity,
            Kind = kind,
            RoutedQuantity = routed,
            ReasonCode = code,
            Reason = reason,
            DecidedAtUtc = at ?? _clock.GetUtcNow()
        };

    private static BrokerageRequestNotSentException NotSent(string code, string reason) =>
        new($"{reason} ({code})") { ReasonCode = code };

    private readonly record struct WindowKey(Guid FundAccountId, string Symbol, OrderSide Side, Guid? SecurityId,
        OrderSessionIntent SessionIntent);

    private sealed class Window(WindowKey key, string id, Task due)
    {
        public WindowKey Key { get; } = key;
        public string Id { get; } = id;
        public Task Due { get; } = due;
        public List<HeldOrder> Members { get; } = [];
        public bool Closed { get; set; }
    }

    private sealed class HeldOrder(IntentNettingMember member)
    {
        public IntentNettingMember Member { get; } = member;
        public TaskCompletionSource Retained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<Task<ExecutionReport>> Dispatch { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
