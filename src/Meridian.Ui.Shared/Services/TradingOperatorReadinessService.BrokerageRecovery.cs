using Meridian.Contracts.Workstation;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Meridian.Strategies.Services;

namespace Meridian.Ui.Shared.Services;

public sealed partial class TradingOperatorReadinessService
{
    private async Task<TradingBrokerageRecoveryDto> BuildBrokerageRecoveryAsync(
        Guid? fundAccountId,
        StrategyRunReadScope? scope,
        WorkstationBrokerageSyncStatusDto? link,
        TradingExecutionReconciliationReadinessDto? reconciliation,
        CancellationToken ct)
    {
        var service = Resolve<LiveBrokeragePortfolioSyncService>();
        var state = fundAccountId.HasValue ? service?.GetStatus(fundAccountId.Value) : null;
        var blockers = state?.BlockingReasons.ToList() ?? [];
        if (!fundAccountId.HasValue)
            blockers.Add("Select an account to inspect broker synchronization and recovery evidence.");
        if (service?.IsActive != true)
            blockers.Add("An active execution gateway is required for broker portfolio recovery.");
        if (state is null)
            blockers.Add("No broker portfolio synchronization is available for this account.");
        if (link is null || service?.CanRecover(link) != true ||
            !string.Equals(link.ProviderId, state?.ProviderId, StringComparison.OrdinalIgnoreCase))
            blockers.Add("The retained account link must match a gateway with complete portfolio evidence.");
        else if (state?.ExternalAccountId is { } externalAccountId
            && state.Contract?.SameAccount(externalAccountId, link.ExternalAccountId) != true)
            blockers.Add("The retained account link changed after synchronization; reconcile the new account.");
        if (reconciliation?.Status != TradingAcceptanceGateStatusDto.Ready)
            blockers.Add(reconciliation?.Detail ?? "Broker order reconciliation evidence is unavailable.");

        var ready = state?.IsReady == true && blockers.Count == 0;
        var reasons = blockers.Distinct(StringComparer.Ordinal).ToArray();
        var snapshot = state?.Snapshot;
        var expiresAt = snapshot?.AccountSnapshot is { } accountSnapshot
            ? new[] { snapshot.RetrievedAt, snapshot.Account.RetrievedAt, accountSnapshot.AsOf }.Min()
                + (service?.MaximumAge ?? TimeSpan.Zero)
            : (DateTimeOffset?)null;
        var portfolio = state is null ? null : new TradingBrokerageRecoveryPortfolioDto(
            snapshot?.Balance.Cash,
            snapshot?.Balance.BuyingPower,
            snapshot?.Balance.Equity,
            snapshot?.Balance.Currency,
            snapshot?.Positions.Count ?? 0,
            snapshot?.RetrievedAt,
            state.LastAttemptAt,
            state.LastSuccessfulSyncAt,
            state.IsComplete,
            state.IsFresh,
            state.IsConsistent && state.IsReconciled,
            reasons,
            expiresAt);

        return new TradingBrokerageRecoveryDto(
            fundAccountId,
            state?.ProviderId ?? link?.ProviderId,
            state?.ExternalAccountId ?? link?.ExternalAccountId,
            ready ? "Ready" : "Blocked",
            ready
                ? "Account holdings, cash and buying power are current and broker orders reconcile with retained local orders."
                : string.Join(" ", reasons),
            portfolio,
            reasons,
            await ResolveAffectedBrokerageRunsAsync(fundAccountId, scope, ready, ct).ConfigureAwait(false))
        {
            OrdersAwaitingBrokerEvidence = fundAccountId.HasValue && Resolve<IOrderManager>() is OrderManagementSystem oms
                ? DescribeOrdersAwaitingBrokerEvidence(oms.GetOrdersAwaitingBrokerEvidence(fundAccountId))
                : null
        };
    }

    /// <summary>
    /// Words each retained order whose broker outcome is unknown. Says only what the retained
    /// state establishes: which outcome is open and how much of the order is not confirmed.
    /// </summary>
    internal static IReadOnlyList<TradingBrokerageOrderAwaitingEvidenceDto> DescribeOrdersAwaitingBrokerEvidence(
        IReadOnlyList<BrokerageOrderAwaitingEvidence> orders) =>
        orders.Select(static order =>
        {
            var state = order.State;
            var (uncertainty, detail) = order.HasPendingAmendment
                ? ("AmendmentOutcome", "A replace was sent and the broker has not confirmed whether it took effect. The original terms may still be working, and the replace may have changed the quantity that can fill.")
                : state.Status switch
                {
                    OrderStatus.PendingNew when order.BrokerOrderId is null => ("SubmissionOutcome",
                        "The order was handed to the broker connection and no acknowledgement has been retained. It may be in flight, working at the broker, or never have arrived; it must not be sent again."),
                    OrderStatus.PendingCancel => ("CancelOutcome",
                        "A cancel was sent and the broker has not confirmed it. The order may still fill."),
                    OrderStatus.Filled or OrderStatus.Cancelled or OrderStatus.Rejected or OrderStatus.Expired => ("TerminalOutcomeUnverified",
                        "The order was last processed as finished, and that has not been confirmed against the broker since. A fill may exist that is not booked here."),
                    _ => ("WorkingOrderUnverified",
                        "The last processed state has not been confirmed against the broker since it was retained. Fills may have occurred that are not booked here.")
                };
            return new TradingBrokerageOrderAwaitingEvidenceDto(
                state.OrderId,
                order.BrokerOrderId,
                state.Symbol,
                state.Side.ToString(),
                state.Quantity,
                state.FilledQuantity,
                OrderQuantities.Unfilled(state.Quantity, state.FilledQuantity),
                state.Status.ToString(),
                uncertainty,
                detail,
                state.StrategyId,
                state.RunId,
                state.CreatedAt,
                state.LastUpdatedAt);
        }).ToArray();

    private async Task<IReadOnlyList<TradingBrokerageAffectedRunDto>> ResolveAffectedBrokerageRunsAsync(
        Guid? fundAccountId,
        StrategyRunReadScope? scope,
        bool ready,
        CancellationToken ct)
    {
        var runs = Resolve<StrategyRunReadService>();
        if (runs is null || !fundAccountId.HasValue)
            return [];

        var visible = scope is null
            ? await runs.GetRunsAsync(ct: ct).ConfigureAwait(false)
            : await runs.GetRunsAsync(strategyId: null, runType: null, scope, ct).ConfigureAwait(false);
        var retainedRunIds = Resolve<IOrderManager>() is OrderManagementSystem oms
            ? oms.GetRetainedBrokerageOrders(fundAccountId)
                .Where(order => !string.IsNullOrWhiteSpace(order.RunId))
                .Select(order => order.RunId!).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var affected = new List<TradingBrokerageAffectedRunDto>();
        foreach (var run in visible.Where(run => run.Mode is StrategyRunMode.Live or StrategyRunMode.Paper))
        {
            var detail = scope is null
                ? await runs.GetRunDetailAsync(run.RunId, ct).ConfigureAwait(false)
                : await runs.GetRunDetailAsync(run.RunId, scope, ct).ConfigureAwait(false);
            if (detail is null)
                continue;

            var accountId = detail.Portfolio?.AccountScopeId;
            foreach (var key in new[] { "accountScopeId", "accountId", "fundAccountId" })
            {
                if (string.IsNullOrWhiteSpace(accountId) && detail.Parameters.TryGetValue(key, out var parameter))
                    accountId = parameter;
            }
            if ((!Guid.TryParse(accountId, out var account) || account != fundAccountId.Value)
                && !retainedRunIds.Contains(run.RunId))
                continue;

            affected.Add(new TradingBrokerageAffectedRunDto(run.RunId, run.StrategyId, run.Status.ToString(),
                ready ? "Account recovery evidence is current; other strategy readiness controls still apply."
                    : "New broker orders remain blocked until this account is synchronized and reconciled."));
        }
        return affected;
    }
}
