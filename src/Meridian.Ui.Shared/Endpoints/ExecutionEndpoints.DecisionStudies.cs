using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Execution.Sdk;
using Meridian.Identity.Auth;
using Meridian.Execution.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class ExecutionEndpoints
{
    internal static string? StudyEnvironment(HttpContext context, LiveBrokeragePortfolioSyncService sync,
        Guid account, BrokeragePortfolioSnapshotDto snapshot, string symbol, string? releasingClientId = null)
    {
        var gateway = context.RequestServices.GetService<IExecutionGateway>();
        var configuration = context.RequestServices.GetService<BrokerageConfiguration>();
        var status = sync.GetStatus(account);
        var orders = context.RequestServices.GetService<IOrderManager>();
        var environment = snapshot.AccountSnapshot?.SourceAttributes?.GetValueOrDefault("environment");
        var queue = context.RequestServices.GetService<RiskEscalationQueueService>();
        if (queue is null || queue.GetUnresolved().Any(entry =>
            (entry.Request.FundAccountId is null || entry.Request.FundAccountId == account)
            && string.Equals(entry.Request.Symbol, symbol, StringComparison.OrdinalIgnoreCase)
            && (releasingClientId is null || entry.Request.ClientOrderId != releasingClientId)))
            return null;
        if (!status.IsReady || !ReferenceEquals(status.Snapshot, snapshot)
            || gateway is not IBrokerageConnectionState connection || gateway.GatewayId != "alpaca"
            || orders is null || !sync.MatchesStudyGateway(gateway, orders)
            || orders.GetExposureReservingOrders().Any(o => o.FundAccountId is null &&
                string.Equals(o.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
            || snapshot.AccountSnapshot is { TradingBlocked: true } or { AccountBlocked: true }
            || environment is not ("paper" or "live")
            || connection.ScopeIdentity != $"{environment}:{snapshot.Account.AccountId}"
            || !BrokerageOrderPlacementGate.Evaluate(configuration, gateway.GatewayId).IsAllowed
            || sync.GetExposureReservingOrders(account).Any(o => string.Equals(o.Symbol, symbol, StringComparison.OrdinalIgnoreCase)))
            return null;
        return environment;
    }

    internal static bool CanReleaseStudy(HttpContext context, OrderRequest order)
    {
        if (order.Metadata?.ContainsKey("studyReview") != true)
            return order.Metadata?.ContainsKey("decisionStudy") != true;
        var sync = context.RequestServices.GetService<LiveBrokeragePortfolioSyncService>();
        var review = sync?.Reviews.ReleasedReview(order);
        return sync is not null && review is not null && review.Expires > WorkstationEndpoints.StudyNow(context)
            && review.Owner.Scope == WorkstationEndpoints.ResolveStrategyRunReadScope(context)
            && StudyEnvironment(context, sync, review.Owner.Account, review.Snapshot, order.Symbol, order.ClientOrderId)
                == review.Environment;
    }

    internal static async Task<IResult> ConfirmStudyAsync(CoverReview review, LiveBrokeragePortfolioSyncService sync,
        HttpContext context, JsonSerializerOptions jsonOptions)
    {
        var id = review.Owner.Account;
        if (!HasExecutionTradingPermission(context, UserPermission.ExecuteTrades)
            || !TryResolveActor(context, out var actor) || actor != review.Owner.Actor
            || await RequireExecutionFundAccountAccessAsync(id, UserPermission.ExecuteTrades, context, jsonOptions,
                requireScopedDecision: true).ConfigureAwait(false) is not null)
            return EndpointHelpers.Forbidden();

        var p = review.Position;
        if (StudyEnvironment(context, sync, id, review.Snapshot, p.Symbol) != review.Environment)
            return WorkstationEndpoints.StudyChanged();

        var position = new ExecutionPositionDetailResponse(
            p.PositionId ?? p.Symbol, p.Symbol, p.Symbol, p.Symbol, null, p.Quantity,
            p.AverageEntryPrice, p.MarketPrice, p.MarketValue, p.UnrealizedPnl, 0,
            p.AssetClass, "Sell", SupportsUpsize: false);
        return await SubmitPositionActionAsync(position, $"decision-study:{review.EvidenceVersion}",
            "ClosePosition", OrderSide.Buy, -p.Quantity, null, id, "Cover", actor, jsonOptions, context, review);
    }
}
