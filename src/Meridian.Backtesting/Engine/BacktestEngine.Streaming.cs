using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;

namespace Meridian.Backtesting.Engine;

public sealed partial class BacktestEngine
{
    private enum StreamAction { Dispatch, Ignore, Replace, Cancel, Withdraw, EvidenceOnly }

    /// <summary>State for one symbol in receipt order. Never revisit a historical strategy decision.</summary>
    private sealed class StreamingMark
    {
        private readonly TradeMarkProjection _prints = new();
        private QuoteSelection? _quote;
        // A second and a minute can end together. Keep their distinct revision
        // histories until the economic clock advances past both windows.
        private readonly Dictionary<string, HashSet<string>> _windows = new(StringComparer.Ordinal);
        private DateTimeOffset _markedAt;
        private bool _tradeMark;
        private bool _quoteMark;
        // Books are tracked apart from the other marks: an observation older than the book is
        // still new to the strategy, so it is dispatched and only its price is passed over.
        private DateTimeOffset _bookAt;
        private bool _bookHoldsMark;
        // A daily bar is stamped at the start of its session and may be on an adjusted price basis,
        // so a book can neither be ordered against its close nor safely mixed with it.
        private bool _hasDailyBar;

        /// <summary>Whether the last applied item may set the price; false when a newer book already has.</summary>
        public bool MarksPrice { get; private set; }

        /// <summary>The last applied item's midpoint when it is a usable order book; otherwise null.</summary>
        public decimal? BookMidpoint { get; private set; }

        public StreamAction Apply(ref MarketEvent item)
        {
            // A derived flow can outlive the legacy print that generated it.
            // It is never an independent observation of trading activity.
            if (item.Payload is EquityPriceReport or OrderFlowStatistics { CauseId: not null } ||
                item.Payload is HistoricalTrade historical && HistoricalTradeIndex.IsPriceReport(item.Source, historical))
                return StreamAction.EvidenceOnly;
            MarksPrice = !_bookHoldsMark;
            BookMidpoint = null;
            switch (item.Payload)
            {
                case LOBSnapshot book:
                    BookMidpoint = Midpoint(book);
                    MarksPrice = !_hasDailyBar && BookMidpoint is not null && book.Timestamp >= _markedAt && book.Timestamp >= _bookAt;
                    if (MarksPrice)
                    {
                        _bookAt = book.Timestamp;
                        _bookHoldsMark = true;
                    }
                    break;

                case TradeAmendment:
                    if (!_prints.Apply(item) || !_tradeMark || _bookHoldsMark)
                        return StreamAction.Ignore;
                    if (_prints.Current is not { } revised)
                        return StreamAction.Cancel;
                    item = item with { Payload = revised };
                    return StreamAction.Replace;

                case Trade trade:
                    if (!_prints.Apply(item) || trade.Timestamp < _markedAt)
                        return StreamAction.Ignore;
                    item = item with { Payload = _prints.Current! };
                    SetMark(trade.Timestamp, trade: true);
                    break;

                case BboQuotePayload quote:
                    var selected = QuoteSelection.Select(_quote, quote, item.Source);
                    if (ReferenceEquals(selected, _quote))
                        return StreamAction.Ignore;
                    _quote = selected;
                    if (!ReferenceEquals(selected.Payload, quote))
                        return StreamAction.Ignore;
                    if (!quote.IsTwoSided)
                        return _quoteMark && !_bookHoldsMark ? StreamAction.Withdraw : StreamAction.Dispatch;
                    if (quote.Timestamp < _markedAt)
                        return StreamAction.Ignore;
                    SetMark(quote.Timestamp, quote: true);
                    break;

                case AggregateBarPayload bar:
                    // Historical aggregates carry no universally reliable price basis.
                    // Admit only known raw equity feeds with a proven receipt.
                    var equityFeed = item.Source switch
                    {
                        MarketDataSources.Polygon => bar.Feed is "stocks" or "stocks:live" or "stocks:delayed",
                        MarketDataSources.Alpaca => UsEquityTradeDate.IsAlpacaStockFeed(bar.Feed),
                        _ => false
                    };
                    if (!AggregateRevision.IsStreaming(item) || !equityFeed || bar.QuoteActivity.HasValue ||
                        item.ReceivedAtUtc == default || bar.IsPartial)
                        return StreamAction.EvidenceOnly;
                    if (bar.EndTime < _markedAt)
                        return StreamAction.Ignore;
                    var publication = AggregateRevision.From(item);
                    if (_markedAt == bar.EndTime)
                    {
                        if (_windows.Count == 0)
                            return StreamAction.Ignore;
                        if (_windows.TryGetValue(publication.WindowId, out var revisions))
                            return revisions.Add(publication.RevisionId) ? StreamAction.Replace : StreamAction.Ignore;
                    }
                    else
                    {
                        SetMark(bar.EndTime);
                    }
                    _windows.Add(publication.WindowId, new(StringComparer.Ordinal) { publication.RevisionId });
                    break;

                case HistoricalBar { AggregateWindow.IsPartial: true }:
                    return StreamAction.EvidenceOnly;

                case HistoricalBar:
                    _hasDailyBar = true;
                    _bookAt = default;
                    SetMark(item.Timestamp);
                    break;
            }
            return StreamAction.Dispatch;
        }

        private void SetMark(DateTimeOffset timestamp, bool trade = false, bool quote = false)
        {
            _markedAt = timestamp;
            _tradeMark = trade;
            _quoteMark = quote;
            _windows.Clear();
            MarksPrice = timestamp >= _bookAt;
            if (MarksPrice)
                _bookHoldsMark = false;
        }

        /// <summary>
        /// Midpoint of the best sized bid and ask, or null when the book cannot price the symbol:
        /// a side is empty, the sides are crossed, or the market is not in normal trading.
        /// </summary>
        private static decimal? Midpoint(LOBSnapshot book)
        {
            if (book.MarketState != MarketState.Normal || book.Bids is null || book.Asks is null)
                return null;

            // Levels are not guaranteed to arrive best first.
            decimal? bid = null, ask = null;
            foreach (var level in book.Bids)
            {
                if (level.Size > 0m && level.Price > 0m && (bid is null || level.Price > bid))
                    bid = level.Price;
            }

            foreach (var level in book.Asks)
            {
                if (level.Size > 0m && level.Price > 0m && (ask is null || level.Price < ask))
                    ask = level.Price;
            }

            return bid <= ask ? bid + (ask - bid) / 2m : null;
        }
    }
}
