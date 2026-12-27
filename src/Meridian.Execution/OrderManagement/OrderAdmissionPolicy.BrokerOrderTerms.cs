using Meridian.Execution.Sdk;

namespace Meridian.Execution.OrderManagement;

internal sealed partial class OrderAdmissionPolicy
{
    internal const string BrokerOrderTermsSource = "broker order terms";
    internal const string OvernightCode = "BROKER_OVERNIGHT_NOT_ACCEPTED";
    internal const string EarlyCloseLateSessionCode = "BROKER_EARLY_CLOSE_LATE_SESSION_NOT_ACCEPTED";

    // The ticker alone does not identify the instrument when the order names its own class.
    private static readonly string[] InstrumentClassMetadataKeys =
        ["sec_type", "security_type", "asset_class", "assetclass", "alpaca:asset_class"];

    /// <summary>
    /// Compares the order with what the brokerage gateway declares it accepts. Empty when the
    /// gateway is not a brokerage gateway (the local paper simulator states its own coverage),
    /// declares nothing, or the order cannot be sized. Nothing is sent to the broker.
    /// </summary>
    internal async Task<IReadOnlyList<BrokerOrderTermFinding>> AssessBrokerOrderTermsAsync(
        PreparedOrderAdmission prepared, GatewayResolvedOrder? resolved, CancellationToken ct)
    {
        if (_gateway is not IBrokerageGateway { BrokerageCapabilities: { } declared } brokerage)
            return [];

        // Preview reaches here without a resolved order when admission refused; size it the same
        // way so both passes read one quantity basis.
        if (resolved is null &&
            (!ValidatedOrder.TryCreate(prepared.SafeRequest, out var validated, out _) ||
             !GatewayResolvedOrder.TryResolve(validated, _gateway, out resolved, out _)))
            return [];

        var request = prepared.SafeRequest;
        var option = OptionsEntitlement.RequiredLevel(request).HasValue;
        var quantityIsUnits = resolved.Sizing is OrderSizing.Quantity;

        // Looked up only when the fractional-share term is in question. Only a positive
        // classification is a fact: "not a known USD equity" also covers an instrument Security
        // Master has not resolved, and an order that states its own instrument class is not
        // identified by its ticker.
        bool? wholeShares = null;
        if (!option && quantityIsUnits && !declared.SupportsFractionalShares &&
            request.Quantity != decimal.Truncate(request.Quantity) && _instrumentCoverage is not null &&
            !StatesInstrumentClass(request) &&
            await _instrumentCoverage.IsUsdEquityAsync(request, ct).ConfigureAwait(false))
            wholeShares = true;

        return BrokerOrderTerms.Assess(
            declared, BrokerName(brokerage), request, new BrokerOrderTermFacts(quantityIsUnits, wholeShares, option));
    }

    /// <summary>
    /// A refusal when the gateway declares it does not accept one of the order's terms. Such an
    /// order would otherwise be refused inside the gateway after dispatch had been attempted,
    /// where the outcome is recorded as uncertain although no order was sent.
    /// </summary>
    private static OrderAdmissionRefusal? BrokerOrderTermsRefusal(IReadOnlyList<BrokerOrderTermFinding> findings) =>
        BrokerOrderTerms.FirstNotAccepted(findings) is { } finding
            ? new OrderAdmissionRefusal(finding.Message, BrokerOrderTermsSource, finding.Code)
            : null;

    /// <summary>
    /// Refuses an overnight order the brokerage gateway does not declare it can send. The broker would
    /// otherwise hold it for a later session than the one the operator chose.
    /// </summary>
    private OrderCheck OvernightAtBroker(OrderCheck check) =>
        _gateway is IBrokerageGateway { BrokerageCapabilities: { SupportsOvernightTrading: false } } brokerage
            ? new(OvernightCode, "blocked",
                $"{BrokerName(brokerage)} does not accept overnight orders through this connection. Extended hours resume at 4:00 AM ET.")
            : check;

    /// <summary>
    /// Refuses an order in the late session after an early close unless the brokerage gateway declares
    /// that it trades then. The order could otherwise be shown as tradable while the broker holds it.
    /// </summary>
    private OrderCheck EarlyCloseLateSessionAtBroker(OrderCheck check) =>
        _gateway is IBrokerageGateway { BrokerageCapabilities: { SupportsEarlyCloseLateSession: false } } brokerage
            ? new(EarlyCloseLateSessionCode, "blocked",
                $"The market closed early today, and it is not confirmed that {BrokerName(brokerage)} trades from 1:00 PM to 5:00 PM ET on early-close days. Queue the order for the next session, or resubmit it then.")
            : check;

    private static string BrokerName(IBrokerageGateway brokerage) =>
        string.IsNullOrWhiteSpace(brokerage.BrokerDisplayName) ? brokerage.GatewayId : brokerage.BrokerDisplayName;

    private static bool StatesInstrumentClass(OrderRequest request) =>
        request.Metadata?.Any(pair => !string.IsNullOrWhiteSpace(pair.Value) &&
            InstrumentClassMetadataKeys.Contains(pair.Key, StringComparer.OrdinalIgnoreCase)) == true;
}
