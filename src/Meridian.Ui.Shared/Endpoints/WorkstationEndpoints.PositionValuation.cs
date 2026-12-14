using System.Globalization;
using Meridian.Contracts.Workstation;
using Meridian.Core.ReferenceData;
using Meridian.Domain.Collectors;
using Meridian.Execution.Sdk;
using Meridian.Ledger;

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
/// callers still choose the mark source and supply any authorized runtime risk evidence.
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
        Unavailable,
        Healthy,
        Observe,
        Constrained
    }

    /// <summary>Retain the price and its source timestamp from the same collector read.</summary>
    internal static (decimal? Price, DateTimeOffset? ObservedAtUtc) ResolveObservedMark(
        string symbol, QuoteCollector? quotes, TradeDataCollector? trades)
    {
        if (string.IsNullOrWhiteSpace(symbol))
            return (null, null);

        if (quotes is not null && quotes.TryGet(symbol, out var quote) && quote is not null)
        {
            // A crossed market has no midpoint and is not a one-sided quote.
            decimal? price = quote.MidPrice is > 0m ? quote.MidPrice
                : quote.BidPrice == 0m && quote.AskPrice > 0m ? quote.AskPrice
                : quote.AskPrice == 0m && quote.BidPrice > 0m ? quote.BidPrice
                : null;
            if (price.HasValue)
                return (price, ObservationTime(quote.Timestamp));
        }

        if (trades?.GetRecentTrades(symbol, 1) is [{ Price: > 0m } trade])
            return (trade.Price, ObservationTime(trade.Timestamp));

        return (null, null);
    }

    private static DateTimeOffset? ObservationTime(DateTimeOffset timestamp) =>
        timestamp == default ? null : timestamp.ToUniversalTime();

    /// <summary>Unrounded values for summary metrics from the same observation used for the row.</summary>
    internal sealed record ValuedHolding(
        WorkstationTradingPositionRow Row,
        decimal? MarketValue,
        decimal? UnrealizedPnl,
        DateTimeOffset? ObservedAtUtc);

    internal static WorkstationTradingPositionRow BuildTradingPositionRow(
        IPosition position, decimal? mark, bool includeExact = false) =>
        ValueHolding(position, mark, includeExact, observedAtUtc: null, asOf: null).Row;

    /// <summary>
    /// Value a signed holding in its market quotation. A face-value bond quoted at 98.60
    /// is worth 0.986 per unit of face. Without a mark only retained P&amp;L is available.
    /// </summary>
    internal static ValuedHolding ValueHolding(
        IPosition position, decimal? mark, bool includeExact, DateTimeOffset? observedAtUtc, DateOnly? asOf,
        string? currency = null, string? financialAccountId = null, DailyPortfolioPriceConfidence? confidence = null,
        bool hasRetainedPnl = true)
    {
        var quotation = position.MarkQuotation;
        var quantity = position.ExactQuantity;
        var multiplier = position.ContractMultiplier;
        var averageQuote = PositionPriceQuotations.ToQuote(position.AverageCostBasis, quotation);
        decimal? marketValue = null;
        decimal? unrealized;
        var price = mark is > 0m ? mark : null;
        if (price.HasValue)
        {
            var unitMark = PositionPriceQuotations.ToUnitPrice(price.Value, quotation);
            marketValue = quantity * unitMark * multiplier;
            unrealized = (unitMark - position.AverageCostBasis) * quantity * multiplier;
        }
        else
        {
            unrealized = hasRetainedPnl ? position.UnrealizedPnl : null;
        }

        var code = includeExact && CurrencyCodeCatalog.TryNormalizeRecognized(currency, out var normalized)
            ? normalized : null;
        var observation = price.HasValue && observedAtUtc is { } observed ? ObservationTime(observed) : null;
        // Collector timestamps locate a quote or trade, but carry no confidence assessment.
        // A broker sync timestamp must never stand in for the observation of its price.
        var freshness = price.HasValue && asOf.HasValue
            ? ValuationFreshnessPolicy.Default.Assess(position.Symbol, null, includeExact ? financialAccountId : null,
                asOf.Value, observation is { } instant ? DateOnly.FromDateTime(instant.UtcDateTime) : null,
                confidence, price)
            : null;

        var row = new WorkstationTradingPositionRow(
            PositionKey: position.Symbol,
            Symbol: position.Symbol,
            Side: quantity >= 0 ? "Long" : "Short",
            Quantity: Math.Abs(quantity).ToString(CultureInfo.InvariantCulture),
            AveragePrice: averageQuote.ToString("F2", CultureInfo.InvariantCulture),
            MarkPrice: price?.ToString("F2", CultureInfo.InvariantCulture) ?? "—",
            DayPnl: "—",
            UnrealizedPnl: unrealized is { } pnl ? FormatHoldingMoney(pnl, code) : "—",
            Exposure: marketValue is { } value ? FormatHoldingMoney(Math.Abs(value), code) : "—",
            MarkFreshness: freshness,
            MarketValue: includeExact ? marketValue?.ToString(CultureInfo.InvariantCulture) : null,
            Currency: code,
            AveragePriceExact: averageQuote.ToString(CultureInfo.InvariantCulture),
            MarkPriceExact: price?.ToString(CultureInfo.InvariantCulture),
            UnrealizedPnlExact: unrealized?.ToString(CultureInfo.InvariantCulture),
            ExposureExact: marketValue is { } signed ? Math.Abs(signed).ToString(CultureInfo.InvariantCulture) : null,
            QuantityValue: includeExact ? WorkstationFinancialValueDto.FromDecimal(quantity, "SignedQuantity") : null,
            ContractMultiplierValue: includeExact ? WorkstationFinancialValueDto.FromDecimal(multiplier, "ContractMultiplier") : null);

        return new ValuedHolding(row, includeExact ? marketValue : null, unrealized, includeExact ? observation : null);
    }

    private static string FormatHoldingMoney(decimal value, string? currency)
    {
        if (!CurrencyCodeCatalog.TryNormalizeRecognized(currency, out var code))
            return $"{value.ToString("#,##0.############################", CultureInfo.InvariantCulture)} · Currency unavailable";

        return code == "USD" ? FormatCurrency(value) : $"{value.ToString(CultureInfo.InvariantCulture)} {code}";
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
        if (portfolioValue <= 0m)
            return FilledBookRiskBand.Unavailable;
        if (totalPnl < portfolioValue * ConstrainedPnlToBookValue)
            return FilledBookRiskBand.Constrained;
        return totalPnl < portfolioValue * ObservePnlToBookValue ? FilledBookRiskBand.Observe : FilledBookRiskBand.Healthy;
    }

    private static WorkstationTradingRiskState BuildBookRisk(
        PortfolioBook? book, decimal gross, decimal net, bool includesCost, WorkstationRiskDescriptor? runtime)
    {
        // A single observation supports a loss band. Maximum drawdown requires a
        // history of peaks and troughs, and available buying power has no usage denominator.
        var band = book?.Realized is { } realized
            ? ClassifyFilledBookRisk(realized + book.Unrealized, book.Value)
            : FilledBookRiskBand.Unavailable;
        var summary = runtime?.Summary ?? (band switch
        {
            FilledBookRiskBand.Healthy => "Book P&L is at least −2% of portfolio value.",
            FilledBookRiskBand.Observe => "Book P&L is below −2% of portfolio value.",
            FilledBookRiskBand.Constrained => "Book P&L is below −5% of portfolio value.",
            _ => "Portfolio risk information is unavailable."
        });
        if (includesCost)
            summary += " Risk exposure includes unmarked positions at cost.";

        return new WorkstationTradingRiskState(
            State: runtime?.State ?? band.ToString(),
            Summary: summary,
            NetExposure: book is not null ? FormatHoldingMoney(net, book.Currency) : "—",
            GrossExposure: book is not null ? FormatHoldingMoney(gross, book.Currency) : "—",
            Var95: "—",
            MaxDrawdown: "—",
            BuyingPowerUsed: "—",
            ActiveGuardrails: runtime?.ActiveGuardrails ?? [],
            Guardrails: runtime?.Guardrails ?? []);
    }
}
