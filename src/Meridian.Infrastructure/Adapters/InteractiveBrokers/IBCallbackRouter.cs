using System.Collections.Concurrent;
using System.Globalization;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Collectors;
using Meridian.Domain.Models;

namespace Meridian.Infrastructure.Adapters.InteractiveBrokers;

/// <summary>
/// Thin adapter that turns raw IB callbacks into domain updates.
/// This file is written to compile without the IBApi package; wire the real EWrapper implementation
/// behind conditional compilation if/when you add the official IB API reference.
/// </summary>
public sealed class IBCallbackRouter
{
    private readonly MarketDepthCollector _depthCollector;
    private readonly TradeDataCollector _tradeCollector;
    private readonly QuoteCollector? _quoteCollector;
    private readonly OptionDataCollector? _optionCollector;

    // requestId/tickerId -> symbol maps
    private readonly ConcurrentDictionary<int, string> _depthTickerMap = new();
    private readonly ConcurrentDictionary<int, string> _tradeTickerMap = new();
    private readonly ConcurrentDictionary<int, string> _quoteTickerMap = new();
    private readonly ConcurrentDictionary<int, OptionContractSpec> _optionTickerMap = new();

    // IB trade ticks carry whole-second times and no ID or sequence, so genuine prints can look
    // identical. Meridian asks for no tick history, so nothing is resent after a reconnect and the
    // arrival is the identity.
    private readonly string _arrivalSession = Guid.NewGuid().ToString("N");
    private long _arrivals;

    // Per-ticker state for building quotes from separate price/size callbacks
    private readonly ConcurrentDictionary<int, QuoteState> _quoteStates = new();

    public IBCallbackRouter(MarketDepthCollector depthCollector, TradeDataCollector tradeCollector, QuoteCollector? quoteCollector = null, OptionDataCollector? optionCollector = null)
    {
        _depthCollector = depthCollector ?? throw new ArgumentNullException(nameof(depthCollector));
        _tradeCollector = tradeCollector ?? throw new ArgumentNullException(nameof(tradeCollector));
        _quoteCollector = quoteCollector;
        _optionCollector = optionCollector;
    }

    public void RegisterDepthTicker(int tickerId, string symbol) => _depthTickerMap[tickerId] = symbol;
    public void RegisterTradeTicker(int tickerId, string symbol) => _tradeTickerMap[tickerId] = symbol;
    public void RegisterQuoteTicker(int tickerId, string symbol)
    {
        _quoteTickerMap[tickerId] = symbol;
        _quoteStates[tickerId] = new QuoteState();
    }

    /// <summary>
    /// Stops routing a cancelled depth request. TWS can still deliver callbacks for a ticker after
    /// cancelMktDepth; without this they reach the symbol's book, which a resubscription has just
    /// reset, and corrupt the replayed book.
    /// </summary>
    public void UnregisterDepthTicker(int tickerId) => _depthTickerMap.TryRemove(tickerId, out _);

    /// <summary>Stops routing a cancelled tick-by-tick trade request.</summary>
    public void UnregisterTradeTicker(int tickerId) => _tradeTickerMap.TryRemove(tickerId, out _);

    /// <summary>Stops routing a cancelled Level 1 request and drops its partial quote state.</summary>
    public void UnregisterQuoteTicker(int tickerId)
    {
        _quoteTickerMap.TryRemove(tickerId, out _);
        _quoteStates.TryRemove(tickerId, out _);
    }

    /// <summary>
    /// Drops every depth, trade and quote ticker registration and any partial quote state, so the
    /// router routes nothing until tickers are registered again. The connection manager calls this
    /// when the connection is lost and before replaying its retained subscriptions on (re)connect,
    /// which keeps the router's tickers exactly equal to the subscriptions it is about to re-send.
    /// Option tickers are left alone: the connection manager does not own them.
    /// </summary>
    public void UnregisterAllStreamingTickers()
    {
        _depthTickerMap.Clear();
        _tradeTickerMap.Clear();
        _quoteTickerMap.Clear();
        _quoteStates.Clear();
    }

    /// <summary>
    /// Clears the symbol's depth book before its request is re-sent (for example on reconnect
    /// replay). TWS replays the whole book as inserts from position 0, so a book that kept its old
    /// levels would hold each one twice.
    /// </summary>
    public void ResetDepthBook(string symbol) => _depthCollector.ResetSymbolStream(symbol);

    /// <summary>
    /// Registers an option contract ticker so that tickOptionComputation callbacks are routed
    /// to the <see cref="OptionDataCollector"/>.
    /// </summary>
    public void RegisterOptionTicker(int tickerId, OptionContractSpec contract) =>
        _optionTickerMap[tickerId] = contract;

    // ---------------------------
    // Depth callbacks (IB shape)
    // ---------------------------

    public void UpdateMktDepth(int tickerId, int position, int operation, int side, double price, double size)
    {
        if (!_depthTickerMap.TryGetValue(tickerId, out var symbol))
            return;

        var upd = new MarketDepthUpdate(
            Timestamp: DateTimeOffset.UtcNow,
            Symbol: symbol,
            Position: (ushort)position,
            Operation: (DepthOperation)operation,
            Side: side == 0 ? OrderBookSide.Bid : OrderBookSide.Ask,
            Price: (decimal)price,
            Size: (decimal)size,
            MarketMaker: null,
            SequenceNumber: 0,
            StreamId: "IB",
            Venue: null,
            Source: MarketDataSources.Ib
        );

        _depthCollector.OnDepth(upd);
    }

    public void UpdateMktDepthL2(int tickerId, int position, string marketMaker, int operation, int side, double price, double size, bool isSmartDepth)
    {
        if (!_depthTickerMap.TryGetValue(tickerId, out var symbol))
            return;

        var upd = new MarketDepthUpdate(
            Timestamp: DateTimeOffset.UtcNow,
            Symbol: symbol,
            Position: (ushort)position,
            Operation: (DepthOperation)operation,
            Side: side == 0 ? OrderBookSide.Bid : OrderBookSide.Ask,
            Price: (decimal)price,
            Size: (decimal)size,
            MarketMaker: marketMaker,
            SequenceNumber: 0,
            StreamId: isSmartDepth ? "IB-SMARTDEPTH" : "IB-L2",
            Venue: marketMaker,
            Source: MarketDataSources.Ib
        );

        _depthCollector.OnDepth(upd);
    }


    // ---------------------------
    // Tick-by-tick trades
    // ---------------------------
    public void OnTickByTickAllLast(int reqId, int tickType, long time, double price, decimal size, string exchange, string specialConditions)
    {
        if (!_tradeTickerMap.TryGetValue(reqId, out var symbol) || !IsTradeSize(size))
            return;

        // IB provides epoch seconds in 'time'
        var ts = DateTimeOffset.FromUnixTimeSeconds(time);

        // Aggressor inference from tickType isn't perfect; keep Unknown if not sure.
        var aggressor = AggressorSide.Unknown;

        var trade = new MarketTradeUpdate(
            Timestamp: ts,
            Symbol: symbol,
            Price: (decimal)price,
            Size: (long)Math.Round(size),
            Aggressor: aggressor,
            SequenceNumber: 0,
            StreamId: "IB-TBT",
            Venue: exchange,
            Source: MarketDataSources.Ib
        )
        {
            ExactSize = FractionalSize(size),
            ArrivalId = string.Create(CultureInfo.InvariantCulture, $"{_arrivalSession}-{Interlocked.Increment(ref _arrivals)}")
        };

        _tradeCollector.OnTrade(trade);
    }

    // ---------------------------
    // Level 1 tick callbacks
    // ---------------------------

    /// <summary>
    /// Handle tick price updates from reqMktData.
    /// </summary>
    public void OnTickPrice(int tickerId, int field, double price, bool canAutoExecute, bool pastLimit)
    {
        if (!_quoteTickerMap.TryGetValue(tickerId, out var symbol))
            return;
        if (!_quoteStates.TryGetValue(tickerId, out var state))
            return;

        var now = DateTimeOffset.UtcNow;

        switch (field)
        {
            case IBTickTypes.BidPrice:
                state.BidPrice = (decimal)price;
                state.BidTimestamp = now;
                TryEmitQuote(tickerId, symbol, state);
                break;
            case IBTickTypes.AskPrice:
                state.AskPrice = (decimal)price;
                state.AskTimestamp = now;
                TryEmitQuote(tickerId, symbol, state);
                break;
            case IBTickTypes.LastPrice:
                state.LastPrice = (decimal)price;
                state.LastTimestamp = now;
                break;
            case IBTickTypes.High:
                state.HighPrice = (decimal)price;
                break;
            case IBTickTypes.Low:
                state.LowPrice = (decimal)price;
                break;
            case IBTickTypes.ClosePrice:
                state.ClosePrice = (decimal)price;
                break;
            case IBTickTypes.Open:
                state.OpenPrice = (decimal)price;
                break;
        }
    }

    /// <summary>
    /// Handle tick size updates from reqMktData.
    /// </summary>
    public void OnTickSize(int tickerId, int field, long size)
    {
        if (!_quoteTickerMap.TryGetValue(tickerId, out var symbol))
            return;
        if (!_quoteStates.TryGetValue(tickerId, out var state))
            return;

        switch (field)
        {
            case IBTickTypes.BidSize:
                state.BidSize = size;
                TryEmitQuote(tickerId, symbol, state);
                break;
            case IBTickTypes.AskSize:
                state.AskSize = size;
                TryEmitQuote(tickerId, symbol, state);
                break;
            case IBTickTypes.LastSize:
                state.LastSize = size;
                break;
            case IBTickTypes.Volume:
                state.Volume = size;
                break;
        }
    }

    /// <summary>
    /// Handle tick string updates (e.g., last timestamp, RT Volume).
    /// </summary>
    public void OnTickString(int tickerId, int field, string value)
    {
        if (!_quoteTickerMap.TryGetValue(tickerId, out var symbol))
            return;
        if (!_quoteStates.TryGetValue(tickerId, out var state))
            return;

        switch (field)
        {
            case IBTickTypes.LastTimestamp:
                // IB sends epoch seconds as string
                if (long.TryParse(value, out var epochSeconds))
                {
                    state.LastTimestamp = DateTimeOffset.FromUnixTimeSeconds(epochSeconds);
                }
                break;
            case IBTickTypes.RTVolume:
                // RT Volume format: price;size;time;total;vwap;single
                // Example: "100.50;200;1704067200000;50000;100.45;true"
                ParseRTVolume(tickerId, symbol, value);
                break;
        }
    }

    /// <summary>
    /// Handle generic tick updates (e.g., halted status, volatility).
    /// </summary>
    public void OnTickGeneric(int tickerId, int field, double value)
    {
        if (!_quoteTickerMap.TryGetValue(tickerId, out var symbol))
            return;
        if (!_quoteStates.TryGetValue(tickerId, out var state))
            return;

        switch (field)
        {
            case IBTickTypes.Halted:
                state.IsHalted = value != 0;
                break;
            case IBTickTypes.Shortable:
                state.ShortableIndicator = value;
                break;
            case IBTickTypes.HistoricalVolatility:
                state.HistoricalVolatility = value;
                break;
            case IBTickTypes.ImpliedVolatility:
                state.ImpliedVolatility = value;
                break;
        }
    }

    /// <summary>
    /// Handle snapshot end callback.
    /// </summary>
    public void OnTickSnapshotEnd(int tickerId)
    {
        // Snapshot complete - could emit final quote state here
        if (!_quoteTickerMap.TryGetValue(tickerId, out var symbol))
            return;
        if (!_quoteStates.TryGetValue(tickerId, out var state))
            return;

        // Force emit whatever state we have
        if (state.BidPrice.HasValue || state.AskPrice.HasValue)
        {
            EmitQuote(symbol, state);
        }
    }

    // ---------------------------
    // Options greeks callback
    // ---------------------------

    /// <summary>
    /// Handles an IB tickOptionComputation callback (tickType 10=Bid, 11=Ask, 12=Last, 13=Model).
    /// Only model ticks (tickType == 13) are used to populate greeks — bid/ask/last option computation
    /// ticks use the same IB callback but carry less reliable IV/greeks values.
    /// </summary>
    /// <param name="tickerId">The IB request id that identifies the option contract.</param>
    /// <param name="tickType">IB tick type: 10=BidOption, 11=AskOption, 12=LastOption, 13=ModelOption.</param>
    /// <param name="impliedVol">Implied volatility (IB transmits -1 when not available).</param>
    /// <param name="delta">Option delta (-1 to +1; IB transmits -2 when not available).</param>
    /// <param name="optPrice">Option price; IB transmits -1 when not available.</param>
    /// <param name="pvDividend">Present value of dividends expected before expiry.</param>
    /// <param name="gamma">Option gamma; IB transmits -2 when not available.</param>
    /// <param name="vega">Option vega; IB transmits -2 when not available.</param>
    /// <param name="theta">Option theta; IB transmits -2 when not available.</param>
    /// <param name="undPrice">Underlying price at time of computation; IB transmits -1 when not available.</param>
    public void OnTickOptionComputation(
        int tickerId,
        int tickType,
        double impliedVol,
        double delta,
        double optPrice,
        double pvDividend,
        double gamma,
        double vega,
        double theta,
        double undPrice)
    {
        // Only process the "model" tick (13) — it carries the authoritative IV and full greeks.
        // Other tickType values (10=BidOption, 11=AskOption, 12=LastOption) are informational.
        if (tickType != 13)
            return;

        if (_optionCollector is null)
            return;

        if (!_optionTickerMap.TryGetValue(tickerId, out var contract))
            return;

        // IB uses sentinel values of -1/-2 for "not available" — skip the update if
        // the two most critical values are missing.
        if (impliedVol < 0 || undPrice <= 0)
            return;

        if (!TryToDecimal(impliedVol, out var impliedVolDecimal) ||
            !TryToDecimal(undPrice, out var underlyingPriceDecimal))
        {
            return;
        }

        var deltaDecimal = TryGreekToDecimal(delta);
        var gammaDecimal = TryGreekToDecimal(gamma, clampNegativeToZero: true);
        var thetaDecimal = TryGreekToDecimal(theta);
        var vegaDecimal = TryGreekToDecimal(vega, clampNegativeToZero: true);
        if (!deltaDecimal.HasValue || !gammaDecimal.HasValue || !thetaDecimal.HasValue || !vegaDecimal.HasValue)
            return;

        decimal? theoreticalPrice = null;
        if (optPrice > 0)
        {
            if (!TryToDecimal(optPrice, out var theoreticalPriceDecimal))
                return;

            theoreticalPrice = theoreticalPriceDecimal;
        }

        var greeks = new GreeksSnapshot(
            Timestamp: DateTimeOffset.UtcNow,
            Symbol: contract.UnderlyingSymbol,
            Contract: contract,
            Delta: deltaDecimal.Value,
            Gamma: gammaDecimal.Value,
            Theta: thetaDecimal.Value,
            Vega: vegaDecimal.Value,
            Rho: 0m,
            ImpliedVolatility: impliedVolDecimal,
            UnderlyingPrice: underlyingPriceDecimal,
            TheoreticalPrice: theoreticalPrice,
            Source: MarketDataSources.Ib);

        _optionCollector.OnGreeksUpdate(greeks);
    }

    private static bool TryToDecimal(double value, out decimal converted)
    {
        if (!double.IsFinite(value) || value < (double)decimal.MinValue || value > (double)decimal.MaxValue)
        {
            converted = 0m;
            return false;
        }

        converted = (decimal)value;
        return true;
    }

    private static decimal? TryGreekToDecimal(double value, bool clampNegativeToZero = false)
    {
        if (value < -1.5)
            return 0m;

        if (!TryToDecimal(value, out var converted))
            return null;

        if (clampNegativeToZero && converted < 0m)
            return 0m;

        return converted;
    }

    private void TryEmitQuote(int tickerId, string symbol, QuoteState state)
    {
        // Only emit when we have both bid and ask with recent timestamps
        if (!state.BidPrice.HasValue || !state.AskPrice.HasValue)
            return;
        if (!state.BidTimestamp.HasValue || !state.AskTimestamp.HasValue)
            return;

        // Emit quote
        EmitQuote(symbol, state);
    }

    private void EmitQuote(string symbol, QuoteState state)
    {
        if (_quoteCollector == null)
            return;

        var quote = new MarketQuoteUpdate(
            Timestamp: state.BidTimestamp ?? state.AskTimestamp ?? DateTimeOffset.UtcNow,
            Symbol: symbol,
            BidPrice: state.BidPrice ?? 0,
            BidSize: state.BidSize ?? 0,
            AskPrice: state.AskPrice ?? 0,
            AskSize: state.AskSize ?? 0,
            SequenceNumber: 0,
            StreamId: "IB-L1",
            Venue: null,
            Source: MarketDataSources.Ib
        );

        _quoteCollector.OnQuote(quote);
    }

    /// <summary>
    /// Parse RT Volume tick string and emit as trade.
    /// Format: price;size;time;total;vwap;single
    /// </summary>
    private void ParseRTVolume(int tickerId, string symbol, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;

        var parts = value.Split(';');
        if (parts.Length < 6)
            return;

        // TWS always writes a period, whatever the culture of this machine.
        if (!decimal.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var price))
            return;
        if (!decimal.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var size) || !IsTradeSize(size))
            return;
        if (!long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var timeMs))
            return;

        var timestamp = DateTimeOffset.FromUnixTimeMilliseconds(timeMs);

        // RT Volume represents a trade. TWS may send the latest value again when the subscription is
        // renewed, so the identity comes from the message: the day's running total differs between
        // genuine prints and repeats with a resend.
        var trade = new MarketTradeUpdate(
            Timestamp: timestamp,
            Symbol: symbol,
            Price: price,
            Size: (long)Math.Round(size),
            Aggressor: AggressorSide.Unknown,
            SequenceNumber: 0,
            StreamId: "IB-RTV",
            Venue: null,
            Source: MarketDataSources.Ib
        )
        {
            ExactSize = FractionalSize(size),
            ArrivalId = string.Create(CultureInfo.InvariantCulture, $"rtv-{timeMs}-{parts[3]}")
        };

        _tradeCollector.OnTrade(trade);
    }

    // TWS sends decimal.MaxValue for an unset size.
    private static bool IsTradeSize(decimal size) => size is >= 0m and <= long.MaxValue;

    // Size stays the rounded share count that whole-share consumers read; ExactSize carries what it
    // cannot hold. Whole sizes leave it null, so their stored form and dedup identity do not change.
    private static decimal? FractionalSize(decimal size) => decimal.IsInteger(size) ? null : size;

    /// <summary>
    /// Internal state for building quotes from separate tick callbacks.
    /// </summary>
    private sealed class QuoteState
    {
        public decimal? BidPrice { get; set; }
        public long? BidSize { get; set; }
        public DateTimeOffset? BidTimestamp { get; set; }

        public decimal? AskPrice { get; set; }
        public long? AskSize { get; set; }
        public DateTimeOffset? AskTimestamp { get; set; }

        public decimal? LastPrice { get; set; }
        public long? LastSize { get; set; }
        public DateTimeOffset? LastTimestamp { get; set; }

        public decimal? HighPrice { get; set; }
        public decimal? LowPrice { get; set; }
        public decimal? OpenPrice { get; set; }
        public decimal? ClosePrice { get; set; }
        public long? Volume { get; set; }

        public bool IsHalted { get; set; }
        public double? ShortableIndicator { get; set; }
        public double? HistoricalVolatility { get; set; }
        public double? ImpliedVolatility { get; set; }
    }
}
