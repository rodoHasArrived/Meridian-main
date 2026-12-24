using Meridian.Contracts.FundStructure;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using Meridian.Identity.Auth;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    private sealed partial class RecordSearch
    {
        // One actively traded symbol, or one often-run strategy, must not push every other
        // record type out of the shared result limit.
        private const int RepeatedRecordLimit = 4;

        // The Orders page lists this many recent fills for a selected account. An older fill would
        // open a page that does not show it.
        private const int RecentFillLimit = 20;

        // A property: static field order is not defined across the files of a partial class.
        private static UserPermission[] AccountPermissions => [UserPermission.ViewTrades, .. OperationsPermissions];

        private async Task SearchAccountsAsync(List<RankedHit> hits)
        {
            // Portfolio reads need ViewTrades on the account; other readers open it in Close.
            var holdings = Has(UserPermission.ViewTrades)
                ? await ReadAccountsAsync([UserPermission.ViewTrades]).ConfigureAwait(false)
                : new Dictionary<Guid, AccountSummaryDto>();
            var accounts = await ReadAccountsAsync(AccountPermissions).ConfigureAwait(false);
            foreach (var account in accounts.Values)
            {
                var id = account.AccountId.ToString("D");
                Add(hits, MatchGuid(account.AccountId, account.AccountCode, account.DisplayName), "Account", id,
                    account.DisplayName, $"{account.AccountType} account {account.AccountCode}", "Current reference",
                    account.OperationalStatus.ToString(),
                    Route(holdings.ContainsKey(account.AccountId) ? "/portfolio" : "/accounting/close", ("fundAccountId", id)));
            }
        }

        private async Task SearchOrdersAsync(List<RankedHit> hits)
        {
            if (context.RequestServices.GetService<IOrderManager>() is not { } orders)
            {
                return;
            }

            // An order with no fund account names no owner, so it cannot be shown to be this
            // company's record. It stays on the Orders page and out of cross-page search.
            var matches = orders.GetOpenOrders()
                .Concat(orders.GetCompletedOrders(int.MaxValue)
                    .Where(static order => order.FilledQuantity > 0m)
                    .GroupBy(static order => order.FundAccountId)
                    .SelectMany(static group => group.Take(RecentFillLimit)))
                .Where(static order => order.FundAccountId.HasValue)
                .DistinctBy(static order => order.OrderId)
                .Select(order => (Order: order, Rank: Match(order.OrderId, order.Symbol)))
                .Where(static match => match.Rank is not null)
                .ToArray();
            if (matches.Length == 0)
            {
                return;
            }

            var accounts = await ReadAccountsAsync([UserPermission.ViewTrades]).ConfigureAwait(false);
            var broker = context.RequestServices.GetService<IPortfolioState>() as BrokeragePortfolioState;
            var found = new List<(OrderState Order, int? Rank, AccountSummaryDto Account)>();
            foreach (var group in matches.GroupBy(static match => match.Order.FundAccountId!.Value))
            {
                if (!accounts.TryGetValue(group.Key, out var account)
                    || !await CanReadTradingBookAsync(orders, broker, group.Key, context).ConfigureAwait(false))
                {
                    continue;
                }

                found.AddRange(group.Select(match => (match.Order, match.Rank, account)));
            }

            foreach (var (order, rank, account) in found
                .OrderBy(static match => match.Rank)
                .ThenByDescending(static match => match.Order.LastUpdatedAt ?? match.Order.CreatedAt)
                .Take(RepeatedRecordLimit))
            {
                Add(hits, rank, "Order", order.OrderId, $"{order.Side} {order.Symbol}", account.DisplayName,
                    $"Submitted {Date(order.CreatedAt)}", order.Status.ToString(),
                    Route("/trading/orders", ("fundAccountId", account.AccountId.ToString("D")), ("orderId", order.OrderId)));
            }
        }

        private async Task SearchStrategyRunsAsync(List<RankedHit> hits)
        {
            if (context.RequestServices.GetService<StrategyRunReadService>() is not { } service)
            {
                return;
            }

            var runs = await service.GetRunsAsync(null, null, ResolveStrategyRunReadScope(context), _ct).ConfigureAwait(false);
            foreach (var (run, rank) in runs
                .Select(run => (Run: run, Rank: Match(run.RunId, run.StrategyId, run.StrategyName)))
                .Where(static match => match.Rank is not null)
                .OrderBy(static match => match.Rank)
                .ThenByDescending(static match => match.Run.StartedAt)
                .Take(RepeatedRecordLimit))
            {
                Add(hits, rank, "Strategy run", run.RunId, run.StrategyName, $"{run.Mode} run",
                    $"Started {Date(run.StartedAt)}", run.Status.ToString(),
                    Route("/strategy/run-ledger", ("runId", run.RunId)));
            }
        }
    }
}
