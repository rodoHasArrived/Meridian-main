using System.Globalization;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// The one place the trading and portfolio workstation reads value a filled book for display:
/// the live-marked position row, filled gross/net exposure, and the P&amp;L-to-book-value band.
/// Both pages describe the same holdings, so they must not each carry their own arithmetic.
/// </summary>
/// <remarks>
/// These are display figures over <see cref="IPosition"/>. They are not the enforced exposure
/// snapshot (<c>Meridian.Risk.IPortfolioExposureProvider</c>, which also reserves open orders)
/// and not the enforced drawdown guardrail (measured from a persisted high-water mark). The
/// callers still choose the mark source and the wording.
/// </remarks>
public static partial class WorkstationEndpoints
{
    /// <summary>Loss against book value, as a fraction, past which a filled book reads "Observe".</summary>
    private const decimal ObservePnlToBookValue = -0.02m;

    /// <summary>Loss against book value, as a fraction, past which a filled book reads "Constrained".</summary>
    private const decimal ConstrainedPnlToBookValue = -0.05m;

    /// <summary>Display band for a filled book's total P&amp;L against its value.</summary>
    internal enum FilledBookRiskBand
    {
        Healthy,
        Observe,
        Constrained
    }

    /// <summary>
    /// Builds one position row. A positive <paramref name="mark"/> drives the mark, unrealized
    /// P&amp;L and exposure; without one the row keeps the position's own unrealized P&amp;L and shows
    /// no mark or exposure rather than presenting cost as a price.
    /// </summary>
    /// <remarks>
    /// <paramref name="mark"/> is a market quote in the position's <see cref="IPosition.MarkQuotation"/>,
    /// while <see cref="IPosition.AverageCostBasis"/> is money per unit of quantity. The two are put on
    /// one basis before they are subtracted or multiplied by quantity, and both price columns are shown
    /// in the market quotation: a face-value bond reads "98.50" against "98.60", not "0.99" against
    /// "98.60" with $9.76m of phantom unrealized P&amp;L.
    /// </remarks>
    internal static WorkstationTradingPositionRow BuildTradingPositionRow(
        IPosition position, decimal? mark, bool includeExact = false)
    {
        var quotation = position.MarkQuotation;
        var hasMark = mark is > 0m;
        var unitMark = hasMark ? PositionPriceQuotations.ToUnitPrice(mark!.Value, quotation) : position.AverageCostBasis;
        var liveUnrealized = (unitMark - position.AverageCostBasis) * position.ExactQuantity * position.ContractMultiplier;
        var liveExposure = Math.Abs(position.ExactQuantity * unitMark * position.ContractMultiplier);
        var unrealized = hasMark ? liveUnrealized : position.UnrealizedPnl;
        var averageQuote = PositionPriceQuotations.ToQuote(position.AverageCostBasis, quotation);

        return new WorkstationTradingPositionRow(
            PositionKey: position.Symbol,
            Symbol: position.Symbol,
            Side: position.ExactQuantity >= 0 ? "Long" : "Short",
            Quantity: Math.Abs(position.ExactQuantity).ToString(CultureInfo.InvariantCulture),
            AveragePrice: averageQuote.ToString("F2", CultureInfo.InvariantCulture),
            MarkPrice: hasMark ? mark!.Value.ToString("F2", CultureInfo.InvariantCulture) : "—",
            DayPnl: "—",
            UnrealizedPnl: FormatCurrency(unrealized),
            Exposure: hasMark ? FormatCurrency(liveExposure) : "—",
            AveragePriceExact: averageQuote.ToString(CultureInfo.InvariantCulture),
            MarkPriceExact: hasMark ? mark!.Value.ToString(CultureInfo.InvariantCulture) : null,
            UnrealizedPnlExact: unrealized.ToString(CultureInfo.InvariantCulture),
            ExposureExact: hasMark ? liveExposure.ToString(CultureInfo.InvariantCulture) : null,
            QuantityValue: includeExact ? WorkstationFinancialValueDto.FromDecimal(position.ExactQuantity, "SignedQuantity") : null,
            ContractMultiplierValue: includeExact ? WorkstationFinancialValueDto.FromDecimal(position.ContractMultiplier, "ContractMultiplier") : null);
    }

    /// <summary>
    /// Gross and net market value of filled positions. Each is valued at
    /// <paramref name="resolveMark"/> when that is positive and at cost otherwise, so an unmarked
    /// holding still counts toward the book totals.
    /// </summary>
    internal static (decimal Gross, decimal Net) ComputeFilledExposure(
        IEnumerable<IPosition> positions,
        Func<string, decimal?> resolveMark)
    {
        var gross = 0m;
        var net = 0m;
        foreach (var position in positions)
        {
            var mark = resolveMark(position.Symbol);
            // The resolved mark is a market quote; cost is already money per unit of quantity.
            var price = mark is > 0m
                ? PositionPriceQuotations.ToUnitPrice(mark.Value, position.MarkQuotation)
                : position.AverageCostBasis;
            var value = position.ExactQuantity * price * position.ContractMultiplier;
            gross += Math.Abs(value);
            net += value;
        }

        return (gross, net);
    }

    /// <summary>
    /// Bands total P&amp;L against book value. Both thresholds are strict, and a book with no
    /// positive value is not banded.
    /// </summary>
    internal static FilledBookRiskBand ClassifyFilledBookRisk(decimal totalPnl, decimal portfolioValue)
    {
        var ratio = portfolioValue > 0m ? totalPnl / portfolioValue : 0m;
        if (ratio < ConstrainedPnlToBookValue)
        {
            return FilledBookRiskBand.Constrained;
        }

        return ratio < ObservePnlToBookValue ? FilledBookRiskBand.Observe : FilledBookRiskBand.Healthy;
    }

    /// <summary>A ratio as a signed percentage, or a dash when the denominator is not positive.</summary>
    internal static string FormatRatioOrDash(decimal numerator, decimal denominator) =>
        denominator > 0m ? FormatPercent(numerator / denominator) : "—";
}
