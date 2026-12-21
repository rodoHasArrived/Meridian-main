using Meridian.Execution.Sdk;
using Meridian.FSharp.Risk;
using Interop = Meridian.FSharp.Interop;

namespace Meridian.Risk.Rules;

/// <summary>
/// Obtains price observations for the F# sizing rules. A missing valuation always blocks
/// a configured ceiling, including amendments that carry a separate reservation delta.
/// </summary>
internal static class OrderNotionalResolver
{
    public const string UnmeasurableReason =
        "No current price is available for this order, so its notional cannot be measured against the configured limits.";

    /// <summary>
    /// Resolve the order once per check. The absolute amount, its sign and the evidence
    /// reported to an operator must all be based on the same observations.
    /// </summary>
    public static RiskTypes.RiskContext? CreateContext(
        OrderRequest request,
        IPortfolioExposureProvider provider,
        bool incremental,
        decimal? maxGrossExposure = null,
        decimal? maxSymbolConcentrationPercent = null,
        decimal? maxOrderNotional = null,
        decimal? escalateOrderNotional = null)
    {
        var snapshot = provider.GetSnapshot(request.FundAccountId);
        var total = Resolve(request, snapshot, sideAwarePriceLookup: provider.TryGetExecutablePrice);
        if (total is null)
            return null;

        // A per-order limit always sees the entire amended order. The portfolio
        // already reserves the previous size, so only the increment is new risk.
        var amount = incremental ? OrderValuation.Increment(request) ?? total : total;
        var symbolExposure = snapshot.GetSymbolExposure(request.Symbol);
        return Interop.RiskInterop.CreatePortfolioContext(
            request, snapshot.GrossExposure, symbolExposure.GrossExposure,
            symbolExposure.ResolveSignedExposureFor(request.FundAccountId),
            snapshot.PortfolioValue, amount, OrderValuation.Signed(request, amount),
            maxGrossExposure, maxSymbolConcentrationPercent, maxOrderNotional, escalateOrderNotional);
    }

    public static decimal? Resolve(
        OrderRequest request,
        PortfolioExposureSnapshot snapshot,
        Func<string, decimal?>? referencePriceLookup = null,
        Func<string, OrderSide, decimal?>? sideAwarePriceLookup = null)
    {
        var basis = OrderValuation.Classify(request);
        if (basis.IsBrokerNotional)
            return basis.Amount;

        if (basis.IsPackage)
        {
            var total = 0m;
            foreach (var leg in request.Legs!)
            {
                // Legacy requests can reach risk without a ValidatedOrder.
                if (leg is null)
                    return null;

                // A combination's buy leg and sell leg cross different sides of the book.
                var live = sideAwarePriceLookup?.Invoke(leg.Symbol, leg.Side) ?? referencePriceLookup?.Invoke(leg.Symbol);
                var value = OrderValuation.MeasureLeg(request, leg, live, FallbackPrice(snapshot, leg.Symbol, live));
                if (value is null)
                    return null;
                total += value.Value;
            }

            return total;
        }

        var quote = sideAwarePriceLookup?.Invoke(request.Symbol, request.Side) ?? referencePriceLookup?.Invoke(request.Symbol);
        return OrderValuation.Measure(request, basis, quote, FallbackPrice(snapshot, request.Symbol, quote));
    }

    // A positive live mark satisfies every valuation basis. Leave invalid-mark
    // handling to the sizing rules, which differ for contracts and cash orders.
    private static decimal FallbackPrice(PortfolioExposureSnapshot snapshot, string symbol, decimal? live) =>
        live is > 0m ? 0m :
        snapshot.SymbolExposures.TryGetValue(symbol, out var exposure) ? exposure.ReferencePrice : 0m;

    internal static bool IsOccOptionSymbol(string symbol) => OrderValuation.IsOccOptionSymbol(symbol);

    public static string? DescribeUnmeasurable(
        OrderRequest request,
        PortfolioExposureSnapshot snapshot,
        Func<string, decimal?>? referencePriceLookup = null,
        Func<string, OrderSide, decimal?>? sideAwarePriceLookup = null) =>
        Resolve(request, snapshot, referencePriceLookup, sideAwarePriceLookup) is null ? UnmeasurableReason : null;

    public static decimal? ResolveIncremental(
        OrderRequest request,
        PortfolioExposureSnapshot snapshot,
        Func<string, decimal?>? referencePriceLookup = null,
        Func<string, OrderSide, decimal?>? sideAwarePriceLookup = null) =>
        OrderValuation.Increment(request) ?? Resolve(request, snapshot, referencePriceLookup, sideAwarePriceLookup);

    public static decimal? ResolveIncrementalSigned(
        OrderRequest request,
        PortfolioExposureSnapshot snapshot,
        Func<string, decimal?>? referencePriceLookup = null,
        Func<string, OrderSide, decimal?>? sideAwarePriceLookup = null) =>
        OrderValuation.Signed(request, ResolveIncremental(request, snapshot, referencePriceLookup, sideAwarePriceLookup));

    public static decimal? ResolveSigned(
        OrderRequest request,
        PortfolioExposureSnapshot snapshot,
        Func<string, decimal?>? referencePriceLookup = null,
        Func<string, OrderSide, decimal?>? sideAwarePriceLookup = null) =>
        request.Legs is { Count: > 1 }
            ? null
            : OrderValuation.Signed(request, Resolve(request, snapshot, referencePriceLookup, sideAwarePriceLookup));
}
