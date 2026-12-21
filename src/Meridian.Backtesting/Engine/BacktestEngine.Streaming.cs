using Meridian.Contracts.Domain;
using Meridian.Domain.Events;

namespace Meridian.Backtesting.Engine;

public sealed partial class BacktestEngine
{
    private enum StreamAction { Dispatch, Ignore, Replace, Cancel, Withdraw, EvidenceOnly }

    /// <summary>State for one symbol in receipt order. Never revisit a historical strategy decision.</summary>
    private sealed class StreamingMark
    {
        private readonly TradeMarkProjection _prints = new();
        private (string Source, BboQuotePayload Payload)? _quote;
        // A second and a minute can end together. Keep their distinct revision
        // histories until the economic clock advances past both windows.
        private readonly Dictionary<string, HashSet<string>> _windows = new(StringComparer.Ordinal);
        private DateTimeOffset _markedAt;
        private bool _tradeMark;
        private bool _quoteMark;

        public StreamAction Apply(ref MarketEvent item)
        {
            switch (item.Payload)
            {
                case TradeAmendment:
                    if (!_prints.Apply(item) || !_tradeMark)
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
                    if (_quote is { } prior && !quote.Supersedes(prior.Payload, prior.Source == item.Source))
                        return StreamAction.Ignore;
                    _quote = (item.Source, quote);
                    if (!quote.IsTwoSided)
                        return _quoteMark ? StreamAction.Withdraw : StreamAction.Dispatch;
                    if (quote.Timestamp < _markedAt)
                        return StreamAction.Ignore;
                    SetMark(quote.Timestamp, quote: true);
                    break;

                case AggregateBarPayload bar:
                    // Historical aggregates carry no universally reliable price basis.
                    // Admit only known raw equity feeds with a proven receipt.
                    if (!AggregateRevision.IsStreaming(item) || string.IsNullOrWhiteSpace(bar.Feed) ||
                        item.Source is not (MarketDataSources.Polygon or MarketDataSources.Alpaca) ||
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

                case HistoricalBar:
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
        }
    }
}
