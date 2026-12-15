using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class ExecutionEndpoints
{
    private static async Task<CancelAllCapability> ReadCancelAllCapabilityAsync(HttpContext context)
    {
        if (!HasExecutionTradingPermission(context, UserPermission.ManageOrders))
            return CancelAllCapability.Unavailable("Order management permission is required.");

        try
        {
            var manager = context.RequestServices.GetService<IOrderManager>();
            if (manager is null)
                return CancelAllCapability.Unavailable("The order manager is offline.");

            var orders = manager.GetOpenOrders();
            var observedAt = DateTimeOffset.UtcNow;
            if (!await CanSweepBookAsync(context, manager, orders).ConfigureAwait(false))
                return CancelAllCapability.Unavailable("Cancellation requires authority to view and manage the entire configured order book. An account grant only covers a manager bound to that account.");

            var ids = orders.Select(static order => order.OrderId).ToArray();
            if (ids.Any(string.IsNullOrWhiteSpace) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
                return CancelAllCapability.Unavailable("The order manager could not establish each open order's identity.");

            var capability = new CancelAllCapability(true, observedAt, null, ids);
            return manager is Meridian.Execution.OrderManagementSystem { ScopedPaperBook: { } book }
                ? capability with
                {
                    ScopeDescription = $"All working orders in the configured paper account {book.FundAccountId:D}, across strategies and sessions. Blotter filters do not limit cancellation.",
                    VerificationLimit = "Only tracked open orders are counted. The paper sweep also covers parked approvals and pending replacements."
                }
                : capability;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !context.RequestAborted.IsCancellationRequested)
        {
            // A failed preview must not hide the circuit breaker or its independent controls.
            GetLogger(context.RequestServices).LogWarning(ex, "The cancel-all preview could not establish the order book.");
            return CancelAllCapability.Unavailable("The order manager could not establish the open book.");
        }
    }

    /// <summary>
    /// True when the request carries any non-whitespace body. Cancel-all accepts no parameters, so
    /// any body is an apparent scope selector the handler would otherwise silently ignore.
    /// </summary>
    private static async Task<bool> HasRequestBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength == 0)
            return false;

        var buffer = new byte[256];
        int read;
        while ((read = await request.Body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                if (buffer[i] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
                    return true;
            }
        }

        return false;
    }

    private static async Task<bool> CanSweepBookAsync(
        HttpContext context, IOrderManager manager, IReadOnlyList<OrderState> orders)
    {
        // The OMS settles in-flight dispatches and obtains a new broker book during a sweep.
        // Authorize the command's lifetime scope, never the accounts visible in one snapshot.
        // Only the bounded paper profile enforces one tenant/company/account on admission.
        var paper = (manager as Meridian.Execution.OrderManagementSystem)?.ScopedPaperBook;
        if (!EndpointAuthorization.HasPermission(context, UserPermission.ViewTrades))
            return false;
        if (paper is not null)
        {
            if (paper.FundAccountId == Guid.Empty
                || !await CanAccessScopedPaperBookAsync(context, paper, UserPermission.ViewTrades).ConfigureAwait(false)
                || !await CanAccessScopedPaperBookAsync(context, paper, UserPermission.ManageOrders).ConfigureAwait(false))
                return false;
        }
        else if (!EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance)
            && (!await EndpointAuthorization.HasScopedPermissionAsync(context, UserPermission.ViewTrades,
                    AccessScopeKindDto.Global, null, context.RequestAborted).ConfigureAwait(false)
                || !await EndpointAuthorization.HasScopedPermissionAsync(context, UserPermission.ManageOrders,
                    AccessScopeKindDto.Global, null, context.RequestAborted).ConfigureAwait(false)))
        {
            return false;
        }

        // Authorize the whole tracked book. Projecting only matching rows here would tell
        // the operator a smaller set of orders is at risk than the actual sweep can affect.
        var accounts = new HashSet<Guid>();
        if (context.RequestServices.GetService<IPortfolioState>() is BrokeragePortfolioState brokerage)
        {
            if (paper is not null || brokerage.FundAccountId is not { } owner)
                return false;
            accounts.Add(owner);
        }

        var targets = manager is Meridian.Execution.OrderManagementSystem concrete
            ? orders.Concat(concrete.GetPendingCancelAllTargets())
            : orders;
        foreach (var order in targets)
        {
            if (paper is not null && order.FundAccountId != paper.FundAccountId)
                return false;
            if (order.FundAccountId is { } account)
                accounts.Add(account);
            else if (order.IntentId.HasValue || !string.IsNullOrWhiteSpace(order.BrokerAccountId))
                return false;
        }

        if (paper is not null || accounts.Count == 0)
            return true;
        foreach (var id in accounts)
        {
            if (id == Guid.Empty || !await FundAccountEndpoints.CanAccessFundAccountBrokerageSyncAsync(id, context).ConfigureAwait(false))
                return false;
        }
        if (EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance))
            return true;

        var allowed = await EndpointAuthorization.AuthorizeScopedManyAsync(context, UserPermission.ManageOrders,
            AccessScopeKindDto.Account, accounts, context.RequestAborted).ConfigureAwait(false);
        return accounts.IsSubsetOf(allowed);
    }

    private static async Task<TradingActionResult> CancelConfiguredBookAsync(HttpContext context, IOrderManager manager)
    {
        var logger = GetLogger(context.RequestServices);
        var actionId = GenerateActionId();
        var authority = OrderSubmissionAuthority.ForKillSwitch(
            TryResolveActor(context, out var actor) ? actor : UnidentifiedKillSwitchActor, actionId);

        KillSwitchSweepResult? sweep;
        try
        {
            sweep = await manager.CancelAllAsync(new OrderCancelAllCommand(authority), context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !context.RequestAborted.IsCancellationRequested)
        {
            // After dispatch, a transport failure cannot establish that no order was cancelled.
            logger.LogError(ex, "Trading action {ActionId}: cancel-all outcome could not be established", actionId);
            sweep = null;
        }

        if (sweep is null)
            return new TradingActionResult(actionId, "Unknown",
                "The order manager did not confirm cancellation. Inspect working orders at the broker before retrying.",
                DateTimeOffset.UtcNow, BrokerViewUnavailable: true)
            { BrokerVerified = false };

        logger.LogInformation(
            "Trading action {ActionId}: cancel-all — cancelled {Cancelled} of {Requested} open order(s), {StillWorking} still working",
            actionId, sweep.Cancelled, sweep.Requested, sweep.StillWorking.Count);

        // Keep provider exception details in the private incident. The public receipt
        // preserves each survivor and its reason even when Describe limits the prose to ten.
        var receipt = sweep with
        {
            BrokerViewError = sweep.BrokerViewUnavailable ? "The broker book could not be verified." : null,
            EvidenceError = sweep.EvidenceError is not null ? "Check the incident record before relying on retained evidence." : null
        };
        return new TradingActionResult(
            actionId, receipt.Outcome.ToString(), receipt.Describe(), DateTimeOffset.UtcNow,
            StillWorking: receipt.StillWorking,
            BrokerViewUnavailable: receipt.BrokerViewUnavailable ? true : null,
            IncidentId: receipt.IncidentId,
            EvidenceRetained: receipt.EvidenceRetained,
            EvidenceError: receipt.EvidenceError)
        {
            BrokerVerified = receipt.BrokerVerified && !receipt.BrokerViewUnavailable,
            LocalBookOnly = receipt.LocalBookOnly,
            BrokerViewError = receipt.BrokerViewError,
            Requested = receipt.Requested,
            Cancelled = receipt.Cancelled
        };
    }
}

/// <summary>Caller-specific eligibility and the observed tracked open orders. A read cannot freeze the working book.</summary>
public sealed record CancelAllCapability(bool Eligible, DateTimeOffset ObservedAt, string? UnavailableReason, string[]? OrderIds)
{
    public string Scope => "ConfiguredOrderManager";
    public string ScopeDescription { get; init; } = "All working orders for the configured order manager, including other accounts and strategies. Account, session and blotter filters do not limit cancellation.";
    public string VerificationLimit { get; init; } = "Only tracked open orders are counted. The sweep also covers parked approvals, pending replacements and broker-only orders it can identify.";
    public int? OpenOrderCount => OrderIds?.Length;

    internal static CancelAllCapability Unavailable(string reason) => new(false, DateTimeOffset.UtcNow, reason, null);
}

/// <summary>Keep the desktop control snapshot flat and caller-specific capability data out of persisted control state.</summary>
public sealed record ExecutionControlsResponse(
    ExecutionCircuitBreakerState CircuitBreaker,
    decimal? DefaultMaxPositionSize,
    IReadOnlyDictionary<string, decimal> SymbolPositionLimits,
    IReadOnlyList<ExecutionManualOverride> ManualOverrides,
    DateTimeOffset AsOf,
    long Version,
    CancelAllCapability CancelAll)
{
    internal static ExecutionControlsResponse From(ExecutionControlSnapshot snapshot, CancelAllCapability cancelAll) =>
        new(snapshot.CircuitBreaker, snapshot.DefaultMaxPositionSize, snapshot.SymbolPositionLimits,
            snapshot.ManualOverrides, snapshot.AsOf, snapshot.Version, cancelAll);
}
