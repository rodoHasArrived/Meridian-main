using Meridian.Execution.Sdk;

namespace Meridian.Execution.OrderManagement;

internal sealed partial class OrderAdmissionPolicy
{
    internal const string BrokerOrderTermsSource = "broker order terms";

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
        var option = IsOption(request);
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

        var brokerName = string.IsNullOrWhiteSpace(brokerage.BrokerDisplayName)
            ? brokerage.GatewayId : brokerage.BrokerDisplayName;
        return BrokerOrderTerms.Assess(
            declared, brokerName, request, new BrokerOrderTermFacts(quantityIsUnits, wholeShares, option));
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

    private static bool StatesInstrumentClass(OrderRequest request) =>
        request.Metadata?.Any(pair => !string.IsNullOrWhiteSpace(pair.Value) &&
            InstrumentClassMetadataKeys.Contains(pair.Key, StringComparer.OrdinalIgnoreCase)) == true;
}
