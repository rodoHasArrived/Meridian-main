using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Execution.Interfaces;
using Meridian.Execution.Models;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Execution.Serialization;
using Microsoft.Extensions.Logging;

namespace Meridian.Execution.Services;

/// <summary>Evaluates the same admission/risk policies without dispatching or taking reservations.</summary>
public sealed class OrderPreviewService : IOrderPreviewService
{
    /// <summary>
    /// Code of the informational checks that state what a passing rule measured. They describe
    /// the order's distance from a limit and take no part in the preview's revision.
    /// </summary>
    public const string MeasuredRuleCheckCode = "RISK_RULE_MEASURED";

    private readonly IExecutionGateway _gateway;
    private readonly IOrderManager _orders;
    private readonly Sdk.ExecutionMode _mode;
    private readonly IRiskValidator _risk;
    private readonly OrderAdmissionPolicy _admission;
    private readonly IOrderMarketReferenceSource _prices;
    private readonly TimeProvider _clock;
    private readonly IOrderInstrumentCoverageSource? _coverage;

    public OrderPreviewService(IExecutionGateway gateway, IOrderManager orders, IRiskValidator risk,
        IOrderMarketReferenceSource prices, ILogger<OrderPreviewService> logger,
        BrokerageConfiguration? configuration = null, ISecurityMasterGate? securityMaster = null,
        ExecutionOperatorControlService? controls = null, IPortfolioState? portfolio = null,
        IOrderSessionPolicy? sessions = null, TimeProvider? clock = null,
        IOrderInstrumentCoverageSource? coverage = null, ILiveOrderReadinessGate? liveReadiness = null,
        IOrderAccountPermissionSource? accountPermissions = null, IOrderConnectionAuthority? orderConnections = null)
    {
        _gateway = gateway;
        _orders = orders;
        _mode = gateway is IExecutionGatewayModeProvider provider
            ? provider.ExecutionMode : BrokerageOrderPlacementGate.ResolveExecutionMode(configuration, gateway.GatewayId);
        _risk = risk;
        _prices = prices;
        _clock = clock ?? TimeProvider.System;
        _coverage = coverage;
        _admission = new OrderAdmissionPolicy(gateway, logger, configuration, securityMaster, controls,
            liveReadinessGate: liveReadiness, portfolioState: portfolio, sessionPolicy: sessions,
            marketReferences: prices, instrumentCoverage: coverage, clock: _clock, accountPermissions: accountPermissions,
            orderConnections: orderConnections);
    }

    public async Task<OrderPreviewResult> PreviewAsync(OrderRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        var now = _clock.GetUtcNow();
        var checks = new List<OrderCheck>();
        var prepared = _admission.Prepare(request, request.ClientOrderId ?? "preview");
        var decision = await _admission.EvaluatePreflightAsync(prepared, ct, observationOnly: true).ConfigureAwait(false);
        var normalized = decision.ResolvedOrder?.Request ?? prepared.SafeRequest;
        if (decision.Refusal is { } refusal)
            checks.Add(new(refusal.ReasonCode ?? "ADMISSION_REJECTED", "blocked", refusal.Reason ?? "Admission refused."));
        else
            checks.Add(new("ADMISSION_CHECKED", "passed", "Structural, sizing, session and execution controls checked."));

        var permission = decision.Refusal is { Source: not "account permissions" }
            ? _admission.CheckAccountPermissions(prepared, observationOnly: true) : default;
        if (permission.Refusal is { } denied)
            checks.Add(new(denied.ReasonCode!, "blocked", denied.Reason!));
        if ((decision.PermissionWarning ?? permission.Warning) is { } warning)
            checks.Add(new("ACCOUNT_PERMISSION_UNKNOWN", "warning", warning));

        // Every term the broker's gateway declares it does not accept is listed, not only the one
        // admission stopped at. A term that could not be checked is a warning: it does not block,
        // because submission does not block on it either.
        var brokerTerms = await _admission.AssessBrokerOrderTermsAsync(
            prepared, decision.ResolvedOrder, ct).ConfigureAwait(false);
        foreach (var term in brokerTerms)
        {
            if (term.Status == BrokerOrderTermStatus.NotAccepted && term.Code != decision.Refusal?.ReasonCode)
                checks.Add(new(term.Code, "blocked", term.Message));
            else if (term.Status == BrokerOrderTermStatus.NotAssessed)
                checks.Add(new(term.Code, "warning", term.Message));
        }
        if (brokerTerms.Count > 0 && brokerTerms.All(term => term.Status == BrokerOrderTermStatus.Accepted))
            checks.Add(new("BROKER_ORDER_TERMS_CHECKED", "passed",
                "Order type, time in force and session are among those the broker connection declares it accepts."));

        if (request.ClientOrderId is { } id && (_orders is OrderManagementSystem oms
            ? oms.IsClientOrderIdUnavailable(id) : _orders.GetOrder(id) is not null))
            checks.Add(new("DUPLICATE_CLIENT_ORDER_ID", "blocked", "This client order ID is already retained; inspect its outcome before retrying."));

        var reference = _prices.GetReference(normalized.Symbol, normalized.Side);
        if (reference is null || reference.Price <= 0m || reference.ObservedAt > now || now - reference.ObservedAt >= TimeSpan.FromSeconds(30))
        {
            reference = null;
            checks.Add(new("REFERENCE_UNAVAILABLE", "blocked", "A fresh executable-side quote is required."));
        }
        var coveredId = _coverage is null ? null : await _coverage.ResolveUsdEquityIdAsync(normalized, ct).ConfigureAwait(false);
        var supported = _coverage is not null && (coveredId.HasValue || await _coverage.IsUsdEquityAsync(normalized, ct).ConfigureAwait(false))
            && normalized.Legs is null or { Count: 0 }
            && normalized.OptionContract is null
            && normalized.Type is OrderType.Market or OrderType.Limit or OrderType.StopMarket or OrderType.StopLimit;
        if (!supported)
            checks.Add(new("PREVIEW_COVERAGE_UNSUPPORTED", "unassessed", "This preview covers single-leg equity market, limit and stop orders only."));
        if (decision.ResolvedOrder is { } admitted && _admission.EvaluateBrokerageNotionalLimit(admitted) is { } limitReason)
            checks.Add(new("BROKERAGE_NOTIONAL_LIMIT", "blocked", limitReason));
        if (decision.ResolvedOrder is { } sized && _orders is OrderManagementSystem manager
            && await manager.EvaluateBrokerageAdmissionLimitsAsync(sized, ct).ConfigureAwait(false) is { } admissionLimit)
            checks.Add(new("BROKERAGE_ADMISSION_LIMIT", "blocked", admissionLimit));
        var requiresApproval = false;
        if (decision.ResolvedOrder is { } resolved)
        {
            if (_risk is IRiskPreviewValidator preview)
            {
                var risk = await preview.PreviewResolvedOrderAsync(resolved, ct).ConfigureAwait(false);
                requiresApproval = risk.RequiresApproval;
                foreach (var violation in risk.Violations)
                    checks.Add(new(violation.Code, risk.RequiresApproval ? "approval" : violation.IsBlocking ? "blocked" : "warning", violation.Message));
                foreach (var message in risk.Warnings)
                    if (!risk.Violations.Any(violation => violation.Message == message))
                        checks.Add(new("RISK_WARNING", "warning", message));
                if (!risk.IsApproved && !requiresApproval && !checks.Any(check => check.Status == "blocked"))
                    checks.Add(new(risk.Code ?? "RISK_REJECTED", "blocked", risk.RejectReason ?? "Risk evaluation refused this order."));
                if (risk.IsApproved)
                    checks.Add(new("RISK_CHECKED", "passed", "Configured risk rules checked without reserving capacity."));

                // What each rule measured, so the ticket shows how close the order sits to a limit
                // before it is sent. Only rules that reported both figures are listed: a rule with
                // nothing configured, or one that decided without quantifying, has no distance to show.
                foreach (var evaluation in risk.Evaluations)
                {
                    if (evaluation is { Outcome: RiskRuleOutcome.Passed or RiskRuleOutcome.PassedWithWarning, ObservedValue: { } observed, LimitValue: { } limit })
                    {
                        checks.Add(new(MeasuredRuleCheckCode, "passed", string.Create(
                            System.Globalization.CultureInfo.InvariantCulture,
                            $"{evaluation.RuleName}: {evaluation.Measure ?? "measured"} {observed:0.####} against a limit of {limit:0.####}.")));
                    }
                }
            }
            else
                checks.Add(new("RISK_PREVIEW_UNAVAILABLE", "unassessed", "The active risk validator does not support observation-only evaluation."));
        }
        // Only the supported single-leg equity route establishes a USD/share basis. Never
        // interpret broker-native dollars, face value, or an option count as shares.
        var book = (_orders as OrderManagementSystem)?.PreviewBook(normalized.FundAccountId);
        var securityId = decision.AccountingSecurityId ?? coveredId;
        if (coveredId is { } identity && (identity == Guid.Empty || decision.AccountingSecurityId is { } admittedId && admittedId != identity ||
            normalized.SecurityId is { } requestedId && requestedId != identity))
        {
            securityId = null;
            checks.Add(new("PREVIEW_IDENTITY_CHANGED", "blocked", "Instrument identity changed. Resolve this ticket again."));
        }
        var quantityOrder = supported && securityId.HasValue && decision.ResolvedOrder?.Sizing is OrderSizing.Quantity;
        decimal? current = null, projected = null, notional = null;
        var multiplier = quantityOrder ? OrderRiskSizingPolicy.ResolveContractMultiplier(normalized) : 1m;
        if (quantityOrder && normalized.FundAccountId is { } account && securityId is { } security)
        {
            current = book?.ReadEquityPreviewQuantity(account, security, normalized.Symbol);
            if (current is { } held)
            {
                try
                {
                    var change = normalized.Side == OrderSide.Buy ? normalized.Quantity : -normalized.Quantity;
                    var sum = checked(held + change);
                    if (Units(sum) == Units(held) + Units(change))
                        projected = sum;
                    else
                        checks.Add(new("POSITION_PRECISION_LOSS", "blocked", "The projected position cannot be represented exactly."));
                }
                catch (OverflowException)
                {
                    checks.Add(new("POSITION_OVERFLOW", "blocked", "Projected position exceeds decimal capacity."));
                }
            }
        }

        var canEstimate = quantityOrder && (book is null || current.HasValue);
        if (supported && reference is not null && normalized.Quantity > 0m)
        {
            try
            {
                var price = normalized.LimitPrice ?? reference.Price;
                notional = decision.ResolvedOrder?.Sizing switch
                {
                    OrderSizing.BrokerNotional dollars => dollars.Amount,
                    OrderSizing.Quantity when canEstimate => OrderRiskSizingPolicy.MeasureOrderValue(normalized.Quantity,
                        price, null, null, multiplier),
                    _ => null
                };
                if (canEstimate && notional is { } estimate &&
                    Units(estimate) * BigInteger.Pow(10, 56) != Units(normalized.Quantity) * Units(price) * Units(multiplier))
                {
                    notional = null;
                    checks.Add(new("NOTIONAL_PRECISION_LOSS", "blocked", "The estimated notional cannot be represented exactly."));
                }
            }
            catch (OverflowException) { checks.Add(new("NOTIONAL_OVERFLOW", "blocked", "Order notional exceeds decimal capacity.")); }
        }
        checks.Add(new("FEES_UNKNOWN", "warning", "Broker commissions and fees are not yet known. Estimated notional excludes costs."));
        var expires = reference is null ? now : reference.ObservedAt.AddSeconds(30);
        if (reference is not null && expires <= _clock.GetUtcNow())
            checks.Add(new("REFERENCE_EXPIRED", "blocked", "The quote expired during evaluation. Run the checks again."));
        var fingerprint = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(normalized, ExecutionJsonContext.Default.OrderRequest));
        var impact = new OrderImpact(normalized.FundAccountId, normalized.Symbol, securityId,
            normalized.Side.ToString(), normalized.Type.ToString(), _mode.ToString(),
            Exact(normalized.Quantity)!, Exact(current), Exact(projected),
            canEstimate && reference is not null ? Exact(normalized.LimitPrice ?? reference.Price) : null,
            !canEstimate || reference is null ? null : normalized.LimitPrice.HasValue ? "Limit"
                : normalized.Side == OrderSide.Buy ? "Ask" : "Bid",
            reference?.ObservedAt, canEstimate ? "USD" : null, canEstimate ? "shares" : null,
            canEstimate ? Exact(multiplier) : null, canEstimate ? Exact(notional) : null,
            current is null ? "No verified equity position for this account and instrument."
                : projected is null ? "Projected position is outside decimal precision." : null, "");
        var result = new OrderPreviewResult(normalized, fingerprint, now, expires,
            checks.All(check => check.Status is not ("blocked" or "unassessed")), requiresApproval,
            notional, null, reference, checks)
        { Impact = impact };

        // Exclude the changing evaluation clock. Keep ticket terms, account, book, route,
        // instrument, quote timestamp/expiry, signed position and every risk check that decides
        // or warns in scope. The measured figures are left out: they move with every mark and
        // fill, and a reviewed ticket must not be refused at submit because a figure that stayed
        // inside its limit changed in the fourth decimal. A figure that crosses a limit changes a
        // deciding check, which is in scope.
        var evidence = JsonSerializer.Serialize(
            result with { EvaluatedAt = default, Checks = [.. checks.Where(check => check.Code != MeasuredRuleCheckCode)] },
            ExecutionJsonContext.Default.OrderPreviewResult);
        var revision = Sha256Digest.ComputeUtf8($"{book?.BookId:D}:{_gateway.GatewayId}:{evidence}");
        return result with { Impact = impact with { Revision = revision } };
    }

    // Even checked decimal arithmetic can silently round. Compare the domain result with
    // exact integer arithmetic in 10^-28 units. A product of three inputs carries two
    // additional factors of 10^28 relative to the result.
    private static BigInteger Units(decimal value)
    {
        var bits = decimal.GetBits(value);
        var magnitude = (BigInteger)(uint)bits[0] | (BigInteger)(uint)bits[1] << 32 | (BigInteger)(uint)bits[2] << 64;
        return (decimal.IsNegative(value) ? -magnitude : magnitude) * BigInteger.Pow(10, 28 - value.Scale);
    }

    private static string? Exact(decimal? value) => value?.ToString(CultureInfo.InvariantCulture);
}
