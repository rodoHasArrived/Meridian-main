using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Models;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Risk;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

using Meridian.Identity.Auth;
using GatewayMode = Meridian.Execution.Sdk.ExecutionMode;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Trading workspace payload composition for the workstation API surface: builds the live trading
/// payload (positions, orders, fills, risk, brokerage, readiness). When neither the execution layer
/// nor the strategy run read service is registered the builder returns null and the route responds
/// 503 — fabricated fixture data is never served as live. The inline trading route lambda and the
/// shared helpers (GetTradingOperatorReadinessAsync, NormalizeOperatorInboxToken,
/// ResolveRuntimeRiskDescriptorAsync,
/// BuildModeComparisons, BuildRunDrillInLinks, FormatCurrency/FormatPercent) remain in core and are
/// reached across the partial.
/// </summary>
public static partial class WorkstationEndpoints
{
    /// <summary>
    /// The host's singleton broker book is readable only once its owning fund account is selected
    /// and authorized. Shared by the trading workspace and the cross-screen counts endpoint so both
    /// hide the same orders.
    /// </summary>
    private static async Task<bool> CanReadBrokerPortfolioAsync(
        BrokeragePortfolioState? brokerPortfolio,
        Guid? fundAccountId,
        HttpContext context) =>
        brokerPortfolio is null
            || fundAccountId.HasValue && brokerPortfolio.FundAccountId == fundAccountId
                && await FundAccountEndpoints.CanAccessFundAccountBrokerageSyncAsync(fundAccountId.Value, context)
                    .ConfigureAwait(false);

    // Account grants apply to paper and retained reads as well as live broker reads.
    // Never accept an empty, ambiguous or unsupported account selector as an unfiltered read.
    private static bool IsValidTradingAccountQuery(Guid? fundAccountId, IQueryCollection query) =>
        !query.ContainsKey("accountId") && fundAccountId != Guid.Empty &&
        (!query.TryGetValue("fundAccountId", out var supplied) || supplied.Count == 1 && fundAccountId.HasValue);

    private static Task<bool> CanReadTradingAccountAsync(Guid? fundAccountId, HttpContext context) =>
        !IsValidTradingAccountQuery(fundAccountId, context.Request.Query) ? Task.FromResult(false)
            : fundAccountId.HasValue
                ? FundAccountEndpoints.CanAccessFundAccountBrokerageSyncAsync(fundAccountId.Value, context)
                : Task.FromResult(true);

    private static Task<bool> CanReadInboxAccountAsync(Guid? fundAccountId, HttpContext context) =>
        IsValidTradingAccountQuery(fundAccountId, context.Request.Query)
            ? CanReadTriageAccountAsync(fundAccountId, context)
            : Task.FromResult(false);

    private static async Task<bool> CanReadTradingBookAsync(
        IOrderManager? oms, BrokeragePortfolioState? broker, Guid? fundAccountId, HttpContext context)
    {
        if (!await CanReadBrokerPortfolioAsync(broker, fundAccountId, context).ConfigureAwait(false))
            return false;

        return oms is not Meridian.Execution.OrderManagementSystem { ScopedPaperBook: { } paper }
            || fundAccountId == paper.FundAccountId &&
                await ExecutionEndpoints.CanAccessScopedPaperBookAsync(context, paper, UserPermission.ViewTrades).ConfigureAwait(false);
    }

    // Open orders, fills and the cross-screen count share exactly the same population.
    // The endpoint already authorized an explicit account. With no selection, check
    // each tagged account before including its orders alongside the host's paper book.
    private static async Task<IReadOnlyList<OrderState>> SelectVisibleOrdersAsync(
        IEnumerable<OrderState> orders, Guid? fundAccountId, HttpContext context, int limit = int.MaxValue)
    {
        var grants = new Dictionary<Guid, bool>();
        var rows = new List<OrderState>();
        foreach (var order in orders)
        {
            if (fundAccountId.HasValue)
            {
                if (order.FundAccountId != fundAccountId)
                    continue;
            }
            else if (order.FundAccountId is { } owner)
            {
                if (!grants.TryGetValue(owner, out var allowed))
                    grants[owner] = allowed = owner != Guid.Empty &&
                        await FundAccountEndpoints.CanAccessFundAccountBrokerageSyncAsync(owner, context).ConfigureAwait(false);
                if (!allowed)
                    continue;
            }
            else if (order.IntentId.HasValue || !string.IsNullOrWhiteSpace(order.BrokerAccountId))
                continue;

            rows.Add(order);
            if (rows.Count == limit)
                break;
        }
        return rows;
    }

    // PR-03: returns typed DTO instead of anonymous object.
    // Returns null when neither the execution layer nor the strategy run read service is
    // registered so the route can respond 503 instead of serving fabricated positions and fills.
    private static async Task<WorkstationTradingPayload?> BuildTradingPayloadAsync(HttpContext context, Guid? fundAccountId = null)
    {
        var readService = context.RequestServices.GetService<StrategyRunReadService>();
        var portfolio = context.RequestServices.GetService<IPortfolioState>();
        var oms = context.RequestServices.GetService<IOrderManager>();
        var brokerPortfolio = portfolio as BrokeragePortfolioState;
        if (portfolio is null && oms is null && readService is null)
            return null;

        var canReadBook = await CanReadTradingBookAsync(oms, brokerPortfolio, fundAccountId, context).ConfigureAwait(false);
        if (!canReadBook)
        {
            // Preserve the account selection and recovery UI without treating a
            // different account's singleton broker or paper book as a flat book.
            portfolio = null;
            oms = null;
        }
        var brokerageConfiguration = context.RequestServices.GetService<BrokerageConfiguration>();

        // Resolve the most relevant paper run (for run-level metadata)
        StrategyRunSummary? run = null;
        if (readService is not null)
        {
            var scope = ResolveStrategyRunReadScope(context);
            var runs = (await readService
                    .GetRunsAsync(
                        strategyId: null,
                        runType: null,
                        scope: scope,
                        ct: context.RequestAborted)
                    .ConfigureAwait(false))
                .Where(candidate => candidate.FundAccountId == fundAccountId)
                .ToArray();
            run = TradingOperatorReadinessService.FindScopedCoveredCallPaperTarget(runs)
                ?? runs.FirstOrDefault(static candidate => candidate.Mode == StrategyRunMode.Paper)
                ?? runs.FirstOrDefault();
        }

        // Keep the account selection and recovery panels usable when the selected
        // portfolio is unavailable. No strategy run can stand in for the book.
        var book = portfolio is not null
            ? await ReadPortfolioBookAsync(context, fundAccountId, oms).ConfigureAwait(false) : null;
        var (holdings, grossExposure, netExposureValue) = ValuePortfolioBook(book, context);
        var positions = holdings.Select(static holding => holding.Row).ToArray();

        // --- Open orders (live OMS when available) — PR-03: typed rows ---
        WorkstationTradingOrderRow[] openOrders;
        var allOrdersVisible = true;
        if (oms is not null)
        {
            var allOpenOrders = oms.GetOpenOrders();
            var visibleOpenOrders = await SelectVisibleOrdersAsync(allOpenOrders, fundAccountId, context).ConfigureAwait(false);
            allOrdersVisible = visibleOpenOrders.Count == allOpenOrders.Count;
            openOrders = visibleOpenOrders.Select(static order => new WorkstationTradingOrderRow(
                OrderId: order.OrderId.ToString(),
                Symbol: order.Symbol,
                Side: order.Side.ToString(),
                Type: order.Type.ToString(),
                Quantity: order.Quantity.ToString(CultureInfo.InvariantCulture),
                LimitPrice: FormatOrderPrice(order.LimitPrice),
                Status: order.Status.ToString(),
                SubmittedAt: order.CreatedAt.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " UTC",
                Origin: order.Origin?.ToString())).ToArray();
        }
        else
        {
            openOrders = [];
        }

        // Runtime guardrails describe the aggregate host. A selected account must
        // never inherit another account's exposure or risk posture.
        var runtimeRisk = !fundAccountId.HasValue && allOrdersVisible && book is not null
            ? await ResolveRuntimeRiskDescriptorAsync(context).ConfigureAwait(false) : null;

        // The guardrail meters measure the same snapshot the pre-trade rules enforce
        // against, which reserves accepted-but-unfilled orders. Displaying filled-only
        // exposure beside them would show, say, $100k gross next to a gross guardrail
        // reading $160k and Constrained — so the headline figures come from that snapshot
        // whenever it is available, and fall back to filled positions when it is not.
        var exposureProvider = book is null ? null : context.RequestServices.GetService<IPortfolioExposureProvider>();
        var exposureSnapshot = !fundAccountId.HasValue && allOrdersVisible ? exposureProvider?.GetSnapshot()
            : brokerPortfolio is not null && exposureProvider is IAccountScopedPortfolioExposureProvider scoped
                ? scoped.GetSnapshot(fundAccountId) : null;
        var includesCost = holdings.Any(static holding => !holding.MarketValue.HasValue);
        if (exposureSnapshot is { IsComplete: true } && exposureSnapshot.FundAccountId == fundAccountId &&
            exposureSnapshot.AsOf != DateTimeOffset.MinValue)
        {
            grossExposure = exposureSnapshot.GrossExposure;
            netExposureValue = exposureSnapshot.NetExposure;
            includesCost = false;
        }

        // --- Fills (completed orders from OMS) — PR-03: typed rows ---
        WorkstationTradingFillRow[] fills;
        if (oms is not null)
        {
            // Apply the display limit after account filtering. Twenty newer records
            // from another account must not crowd the selected account out.
            var filledOrders = oms.GetCompletedOrders(int.MaxValue).Where(static order => order.FilledQuantity > 0m);
            var visibleFills = await SelectVisibleOrdersAsync(filledOrders, fundAccountId, context, 20).ConfigureAwait(false);
            fills = visibleFills.Select(static order => new WorkstationTradingFillRow(
                FillId: order.OrderId.ToString(),
                OrderId: order.OrderId.ToString(),
                Symbol: order.Symbol,
                Side: order.Side.ToString(),
                Quantity: order.FilledQuantity.ToString(CultureInfo.InvariantCulture),
                Price: FormatOrderPrice(order.AverageFillPrice),
                Venue: "—",
                Timestamp: (order.LastUpdatedAt ?? order.CreatedAt).ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " UTC")).ToArray();
        }
        else
        {
            fills = Array.Empty<WorkstationTradingFillRow>();
        }

        var readiness = await GetTradingOperatorReadinessAsync(fundAccountId, context).ConfigureAwait(false);
        var intentKey = await ResolvePaperIntentStorageKeyAsync(oms, context).ConfigureAwait(false);

        var gateway = canReadBook ? context.RequestServices.GetService<IExecutionGateway>() : null;
        var (brokerage, mode) = BuildBrokerageState(gateway, brokerageConfiguration, book, run);
        var metrics = BuildPortfolioMetrics(book, holdings, null);
        WorkstationMetricCard TradingMetric(string source, string destination) =>
            metrics.Single(metric => metric.Id == source) with { Id = destination };

        return new WorkstationTradingPayload(
            Metrics:
            [
                TradingMetric("portfolio-net-pnl", "trading-net-pnl"),
                new WorkstationMetricCard("trading-open-orders", "Open Orders",
                    oms is null ? "Unavailable" : openOrders.Length.ToString(CultureInfo.InvariantCulture)),
                TradingMetric("portfolio-cash", "trading-cash"),
                TradingMetric("portfolio-value", "trading-portfolio-value")
            ],
            Positions: positions,
            OpenOrders: openOrders,
            Fills: fills,
            Risk: BuildBookRisk(book, grossExposure, netExposureValue, includesCost, runtimeRisk),
            Brokerage: brokerage,
            Readiness: readiness,
            Comparisons: run is null ? Array.Empty<WorkstationModeComparisonGroup>() : BuildModeComparisons([run]),
            DrillIn: run is null ? null : BuildRunDrillInLinks(run),
            ManualOrderEntry: oms is null ? null : ManualEntryForMode(mode),
            ScopedPaperOrderIntentKey: intentKey)
        {
            PositionsAvailable = book is not null,
            OrdersAvailable = oms is not null,
            FundAccountId = fundAccountId
        };
    }

    // Keep two display places for whole prices and every significant SDK decimal beyond cents.
    private static string FormatOrderPrice(decimal? price) =>
        price?.ToString("0.00##########################", CultureInfo.InvariantCulture) ?? "—";

    // The order ticket and the brokerage card must describe the same gateway observation.
    // A retained run, portfolio balance or registered OMS cannot establish feed health.
    private static (WorkstationTradingBrokerageState State, GatewayMode? Mode) BuildBrokerageState(
        IExecutionGateway? gateway, BrokerageConfiguration? configuration, PortfolioBook? book,
        StrategyRunSummary? run = null)
    {
        var mode = ResolveGatewayMode(gateway, configuration);
        var validation = BrokerageValidationEvaluator.Evaluate(configuration);
        var provider = gateway is not null && !string.IsNullOrWhiteSpace(gateway.GatewayId)
            && !string.Equals(gateway.GatewayId, validation.GatewayId, StringComparison.OrdinalIgnoreCase)
            ? gateway.GatewayId : validation.GatewayDisplayName;
        var notes = new List<string>
        {
            book is null ? "No portfolio is available for this scope." : "Portfolio balances are reported by the selected book."
        };
        if (book is null && run?.Mode == StrategyRunMode.Paper && run.Promotion?.SuggestedNextMode == StrategyRunMode.Live)
            notes.Add(validation.HasBlockingGap ? $"Live promotion remains blocked. {validation.Summary}" : validation.Summary);

        var state = new WorkstationTradingBrokerageState(
            Provider: provider,
            Account: book?.AccountId?.ToString("D") ?? "—",
            Environment: mode switch
            {
                GatewayMode.Live => "live",
                GatewayMode.Paper => "paper",
                GatewayMode.Simulation => "simulation",
                _ => "unknown"
            },
            Connection: gateway is null ? "Unknown" : gateway.IsConnected ? "Connected" : "Disconnected",
            LastHeartbeat: "—",
            OrderIngress: "—",
            FillFeed: "—",
            Notes: notes);
        return (state, mode);
    }

    private static GatewayMode? ResolveGatewayMode(IExecutionGateway? gateway, BrokerageConfiguration? configuration) =>
        gateway is null ? null
            : gateway is IExecutionGatewayModeProvider provider ? provider.ExecutionMode
            : BrokerageOrderPlacementGate.ResolveExecutionMode(configuration, gateway.GatewayId);

    /// <summary>
    /// Mirrors the OMS's routing mode for the active gateway: manual orders are refused live
    /// (<c>MANUAL_LIVE_INTENT_CONTRACT_NOT_REVIEWED</c>) and admitted in paper.
    /// </summary>
    public static WorkstationManualOrderEntry? ResolveManualOrderEntry(
        IExecutionGateway? gateway,
        BrokerageConfiguration? configuration) =>
        ManualEntryForMode(ResolveGatewayMode(gateway, configuration));

    private static WorkstationManualOrderEntry? ManualEntryForMode(GatewayMode? mode)
    {
        if (mode is not (GatewayMode.Live or GatewayMode.Paper or GatewayMode.Simulation))
            return null;

        return mode == GatewayMode.Live
            ? new WorkstationManualOrderEntry(
                Available: false,
                ReasonCode: OrderAuthorityReasonCodes.ManualLiveIntentContractNotReviewed,
                Reason: "Manual live orders are not available: they need a reviewed manual-intent authority contract, which is not yet defined. Live orders route only from promoted strategy runs.")
            : new WorkstationManualOrderEntry(Available: true, ReasonCode: null, Reason: null);
    }

    private static async Task<string?> ResolvePaperIntentStorageKeyAsync(IOrderManager? oms, HttpContext context)
    {
        if (oms is not Meridian.Execution.OrderManagementSystem { SupportsScopedPaperIntents: true, ScopedPaperBook: { } book } ||
            !EndpointAuthorization.TryResolveActor(context, out var actor) ||
            !await ExecutionEndpoints.CanAccessScopedPaperBookAsync(context, book, UserPermission.ManageOrders).ConfigureAwait(false))
            return null;

        return Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new { book.TenantId, book.CompanyId, book.FundAccountId, Actor = actor }));
    }
}
