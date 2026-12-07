using Meridian.Execution.Sdk;

namespace Meridian.Execution.OrderManagement;

internal sealed partial class OrderAdmissionPolicy
{
    internal const string BrokerOrderTermsSource = "broker order terms";

    /// <summary>
    /// Compares the order with what the brokerage gateway declares it accepts. Empty when the
    /// gateway is not a brokerage gateway (the local paper simulator states its own coverage).
    /// Nothing is sent to the broker.
    /// </summary>
    internal async Task<IReadOnlyList<BrokerOrderTermFinding>> AssessBrokerOrderTermsAsync(
        PreparedOrderAdmission prepared, GatewayResolvedOrder? resolved, bool observationOnly, CancellationToken ct)
    {
        if (_gateway is not IBrokerageGateway brokerage)
            return [];

        var request = prepared.SafeRequest;
        var option = IsOption(request);
        var quantityIsUnits = resolved is null
            ? BrokerNotionalMetadata.TryRead(request.Metadata, request.Quantity) is null
            : resolved.Sizing is OrderSizing.Quantity;

        // Only a positive classification is a fact. "Not a known USD equity" also covers an
        // instrument Security Master has not resolved, so it stays unknown.
        bool? wholeShares = null;
        if (!option && quantityIsUnits && _instrumentCoverage is not null &&
            await _instrumentCoverage.IsUsdEquityAsync(request, ct).ConfigureAwait(false))
            wholeShares = true;

        decimal? availableUnits = null;
        if (!option && quantityIsUnits && request.Side == OrderSide.Sell &&
            !brokerage.BrokerageCapabilities.SupportsShortSelling)
        {
            var account = OrderAuthorityResolver.Root(prepared.Authority).AccountGrant?.FundAccountId;
            if (observationOnly)
                account ??= request.FundAccountId;
            if (account is { } id && id == request.FundAccountId &&
                _accountPermissions?.GetPermissions(id, request.Symbol) is { IsFresh: true } permissions)
                availableUnits = permissions.AvailableUnits;
        }

        return BrokerOrderTerms.Assess(
            brokerage.BrokerageCapabilities,
            brokerage.BrokerDisplayName,
            request,
            new BrokerOrderTermFacts(quantityIsUnits, wholeShares, option, availableUnits));
    }

    /// <summary>
    /// A refusal when the gateway declares it does not accept one of the order's terms. Such an
    /// order would otherwise be refused inside the gateway after dispatch had been attempted,
    /// where the outcome is recorded as uncertain although nothing was sent.
    /// </summary>
    private static OrderAdmissionRefusal? BrokerOrderTermsRefusal(IReadOnlyList<BrokerOrderTermFinding> findings) =>
        BrokerOrderTerms.FirstNotAccepted(findings) is { } finding
            ? new OrderAdmissionRefusal(finding.Message, BrokerOrderTermsSource, finding.Code)
            : null;
}
