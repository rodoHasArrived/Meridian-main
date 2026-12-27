using Meridian.Execution.Sdk;
using Meridian.Execution.Interfaces;
using Meridian.Contracts.Operations;
using Meridian.FSharp.Trading;

namespace Meridian.Execution.PaperMatching;

/// <summary>
/// The observed market data in effect for one symbol at paper-matching time: the last
/// best-bid/offer quote, the last trade print, and the last completed bar, whichever are
/// available. The observation defines the price envelope a paper fill may never leave —
/// fills are anchored to observed market data, not fabricated prices.
/// </summary>
public readonly record struct PaperMarketObservation
{
    /// <summary>Conservative input population for the price envelope and execution-cost model.</summary>
    public IReadOnlyList<MarketDataInputEvidence>? MarketDataEvidence { get; init; }

    internal Meridian.Contracts.Domain.Models.BboQuotePayload? Quote { get; init; }

    // A local counter cannot establish replenishment within a single timestamp.
    internal static bool AdvancesBook(BboQuotePayload prior, BboQuotePayload quote) =>
        quote.Timestamp > prior.Timestamp ||
        (quote.Timestamp == prior.Timestamp && prior.IsProviderSequence && quote.IsProviderSequence &&
         quote.SequenceNumber > prior.SequenceNumber && quote.StreamId == prior.StreamId &&
         quote.Venue == prior.Venue && quote.Origin?.Feed == prior.Origin?.Feed);

    internal string? DisplayedSizeRejection(OrderRequest request)
    {
        if (Quote is null || !string.Equals(Quote.Symbol, request.Symbol, StringComparison.OrdinalIgnoreCase) ||
            BidPrice is not > 0 || AskPrice is not > 0 || AskPrice <= BidPrice)
            return "Paper market order requires an uncrossed two-sided quote for the requested symbol.";
        if (Quote.BidSize <= 0 || Quote.AskSize <= 0)
            return "Paper market order requires positive displayed size on both sides.";

        var buy = request.Side == OrderSide.Buy;
        var size = buy ? Quote.AskSize : Quote.BidSize;
        return request.Quantity > size
            ? $"Paper market order exceeds displayed {(buy ? "ask" : "bid")} size of {size}."
            : null;
    }

    /// <summary>Best observed bid price, when a quote has been seen.</summary>
    public decimal? BidPrice { get; init; }

    /// <summary>Best observed ask price, when a quote has been seen.</summary>
    public decimal? AskPrice { get; init; }

    /// <summary>Last observed trade price, when a trade print has been seen.</summary>
    public decimal? LastTradePrice { get; init; }

    /// <summary>Low of the last observed bar, when bar data is in effect.</summary>
    public decimal? BarLow { get; init; }

    /// <summary>High of the last observed bar, when bar data is in effect.</summary>
    public decimal? BarHigh { get; init; }

    /// <summary>Close of the last observed bar, when bar data is in effect.</summary>
    public decimal? BarClose { get; init; }

    /// <summary>
    /// True when the symbol has tick data but none of it is inside the configured freshness
    /// window (<see cref="PaperObservationFreshnessPolicy"/>). A stale observation carries no
    /// prices: nothing fills, triggers, or prices against it.
    /// </summary>
    public bool IsStale { get; init; }

    /// <summary>The observation of a symbol whose tick feed has stalled.</summary>
    public static PaperMarketObservation Stale => new() { IsStale = true };

    private PaperPrices Observed => new(BidPrice, AskPrice, LastTradePrice, BarLow, BarHigh, BarClose);

    internal PaperPrices Prices
    {
        get
        {
            if (IsStale)
                return default;
            return Observed;
        }
    }

    /// <summary>True when at least one usable observed price is present.</summary>
    public bool HasAnyObservation => !IsStale && Observed.HasAnyObservation;

    /// <summary>
    /// Lower bound of the observed price envelope: the minimum across every observed
    /// price component present (bid, last trade, bar low/close).
    /// </summary>
    public decimal? EnvelopeLow => IsStale ? null : Observed.EnvelopeLow;

    /// <summary>
    /// Upper bound of the observed price envelope: the maximum across every observed
    /// price component present (ask, last trade, bar high/close).
    /// </summary>
    public decimal? EnvelopeHigh => IsStale ? null : Observed.EnvelopeHigh;

    /// <summary>Quote midpoint when both sides of the book have been observed.</summary>
    public decimal? MidPrice => IsStale ? null : Observed.MidPrice;

    /// <summary>
    /// The price a stop on <paramref name="side"/> triggers against: the last trade, then the
    /// bar close, and only then the side the order would cross. <see langword="null"/> when
    /// nothing has been observed.
    /// <para>
    /// This is the single definition of that precedence, and it exists as one method precisely
    /// so it cannot drift. Both the matcher (which decides whether a stop fires) and the
    /// pre-trade fat-finger guard (which decides whether a stop is on the wrong side of the
    /// market and would fire on arrival) resolve through here. A guard that reconstructed the
    /// precedence separately would disagree with the engine on exactly the cases that matter —
    /// approving an already-triggered stop, or refusing one that is still resting.
    /// </para>
    /// </summary>
    public decimal? ResolveStopTriggerPrice(OrderSide side) => IsStale ? null : Observed.Trigger(side);

    /// <summary>
    /// The price an order on <paramref name="side"/> would trade against: the side it crosses,
    /// then the last trade, then the bar close. <see langword="null"/> when nothing is observed.
    /// <para>
    /// The single definition of that precedence, shared for the same reason as
    /// <see cref="ResolveStopTriggerPrice"/>: the matcher decides whether a limit is marketable
    /// from this, and the pre-trade fat-finger guard decides whether that limit is priced through
    /// the market. A guard missing a leg the matcher has — the bar close, on a bar-driven session
    /// with no quote or print — refuses as unmeasurable an order the engine would happily evaluate.
    /// </para>
    /// </summary>
    public decimal? ResolveAggressiveReferencePrice(OrderSide side) => IsStale ? null : Observed.Touch(side);

    /// <summary>Explains the aggressive price using the same normalized inputs as matching.</summary>
    public SelectedPrice ExplainTouch(OrderSide side) =>
        IsStale ? PriceSelection.Stalled : Observed.SelectTouch(side);

    /// <summary>Explains which field supplies the stop reference, independently of the fill price.</summary>
    public SelectedPrice ExplainTrigger(OrderSide side) =>
        IsStale ? PriceSelection.Stalled : Observed.SelectTrigger(side);

    /// <summary>Classifies the admitted quote without changing paper-match/1 precedence.</summary>
    public QuoteShape DescribeQuote() => IsStale ? QuoteShape.Missing : PriceSelection.Shape(BidPrice, AskPrice);

    /// <summary>
    /// Captures the current observation for <paramref name="symbol"/> from a live feed
    /// adapter. Non-positive prices are treated as absent. Returns an empty observation
    /// when no feed is wired or nothing has been observed yet.
    /// </summary>
    public static PaperMarketObservation Capture(ILiveFeedAdapter? feed, string symbol)
    {
        if (feed is null || string.IsNullOrWhiteSpace(symbol))
        {
            return default;
        }

        // One coherent snapshot rather than paired independent reads: reading quote and trade
        // separately let a capture racing a market update observe the quote from before the
        // update and the trade from after it, producing a fill envelope that was never in
        // effect (#2676).
        return FromSnapshot(feed.GetSnapshot(symbol));
    }

    /// <summary>Projects one coherent feed snapshot into an observation.</summary>
    internal static PaperMarketObservation FromSnapshot(in MarketDataSnapshot snapshot)
    {
        var evidence = new List<MarketDataInputEvidence>();
        decimal? bid = null;
        decimal? ask = null;
        if (snapshot.Quote is { } quote)
        {
            bid = Positive(quote.BidPrice);
            ask = Positive(quote.AskPrice);
            if (bid is not null || ask is not null)
                evidence.AddRange(snapshot.QuoteEvidence ?? [new(EventReference: $"quote:{quote.SequenceNumber}", ObservedAt: quote.Timestamp)]);
        }

        decimal? lastTrade = snapshot.Trade is { } trade ? Positive(trade.Price) : null;
        if (lastTrade is not null && snapshot.Trade is { } observedTrade)
            evidence.AddRange(snapshot.TradeEvidence ?? [new(EventReference: $"trade:{observedTrade.SequenceNumber}", ObservedAt: observedTrade.Timestamp)]);

        decimal? barLow = null;
        decimal? barHigh = null;
        decimal? barClose = null;
        if (snapshot.Bar is { } bar)
        {
            barLow = Positive(bar.Low);
            barHigh = Positive(bar.High);
            barClose = Positive(bar.Close);
            if (barLow is not null || barHigh is not null || barClose is not null)
                evidence.AddRange(snapshot.BarEvidence ?? [new(ProviderId: bar.Source,
                    EventReference: $"bar:{bar.SequenceNumber}", ObservedAt: bar.ToTimestampUtc())]);
        }

        return new PaperMarketObservation
        {
            Quote = snapshot.Quote,
            BidPrice = bid,
            AskPrice = ask,
            LastTradePrice = lastTrade,
            BarLow = barLow,
            BarHigh = barHigh,
            BarClose = barClose,
            MarketDataEvidence = MarketDataInputEvidenceTags.Freeze(evidence)
        };
    }

    /// <summary>
    /// Builds a degenerate observation from a caller-supplied simulated price (the
    /// documented <c>Market</c>-order seam where the caller provides its own mark).
    /// The envelope collapses to that single price.
    /// </summary>
    public static PaperMarketObservation FromCallerPrice(decimal price) =>
        Positive(price) is { } positive
            ? new PaperMarketObservation { LastTradePrice = positive }
            : default;

    private static decimal? Positive(decimal value) => value > 0m ? value : null;
}
