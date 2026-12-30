using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;

namespace Meridian.Storage.Replay;

public sealed partial class JsonlReplayer
{
    // Before the adapters separated price reports, the collector could also
    // include one in later rolling summaries. Their cause IDs name the newest
    // print only. Without the full set of inputs, do not guess a corrected VWAP.
    private sealed class LegacyPriceReports
    {
        private readonly record struct Report(long Time, DateTimeOffset Received, long Monotonic);
        private readonly Dictionary<(string Source, string Symbol, string Cause), Report> _causes = [];
        private readonly Dictionary<(string Source, string Symbol, long Bucket), List<Report>> _byTime = [];
        private readonly Dictionary<string, MarketEvent> _corrections = new(StringComparer.Ordinal);
        public bool HasCorrections => _corrections.Count > 0;

        public void Observe(MarketEvent evt, Trade legacy)
        {
            AddCause(evt, legacy.Symbol, legacy.NativeIdentity());
            AddWindow(evt, legacy.Symbol, legacy.Timestamp);
        }

        public static bool IsLegacyCorrection(string source, TradeAmendment change) =>
            source == MarketDataSources.Alpaca && UsEquityTradeDate.IsAlpacaStockFeed(change.Feed) &&
            change is { Action: "correction", CorrectedSize: > 0 } &&
            EquityPriceReport.ClassifyAlpaca(change.Tape, change.CorrectedConditions) is { } kind &&
            change.CorrectedPriceReport != kind;

        public void ObserveCorrection(MarketEvent evt, TradeAmendment change)
        {
            var id = change.Identity();
            if (AddCause(evt, change.Symbol, id))
                _corrections[id] = evt;
        }

        private bool AddCause(MarketEvent evt, string symbol, string cause)
        {
            var key = (evt.Source, symbol, cause);
            if (_causes.TryGetValue(key, out var prior) &&
                (prior.Received, prior.Monotonic).CompareTo((evt.ReceivedAtUtc, evt.ReceivedAtMonotonic)) <= 0)
                return false;
            _causes[key] = new Report(evt.Timestamp.UtcTicks, evt.ReceivedAtUtc, evt.ReceivedAtMonotonic);
            return true;
        }

        // A replacement has its own publication time, but rolling quantity was
        // attributed to the original execution time. Only archives with an old
        // price correction need this extra bounded spool pass. No later receipt
        // can invalidate a summary observed before the correction.
        public async Task LinkOriginalsAsync(SpoolPageReader pages, TradeLifecycle evidence, CancellationToken ct)
        {
            var linked = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                var page = await pages.ReadPageAsync(ct).ConfigureAwait(false);
                if (page.Count == 0)
                    break;
                foreach (var item in page)
                {
                    ct.ThrowIfCancellationRequested();
                    if (item.Source != MarketDataSources.Alpaca || item.Payload is not Trade original)
                        continue;
                    var known = (item.ReceivedAtUtc, item.ReceivedAtMonotonic);
                    foreach (var (change, received, order) in evidence.LinkedAmendments(item.Source, original))
                    {
                        // A correction can arrive before the original or before
                        // any intermediate link in its chain. Keep the latest
                        // receipt required to apply it, including ties in UTC.
                        if (known.CompareTo((received, order)) < 0)
                            known = (received, order);
                        var id = change.Identity();
                        if (!_corrections.TryGetValue(id, out var receipt))
                            continue;
                        linked.Add(id);
                        AddWindow(receipt with
                        {
                            ReceivedAtUtc = known.ReceivedAtUtc,
                            ReceivedAtMonotonic = known.ReceivedAtMonotonic
                        }, change.Symbol, original.Timestamp);
                    }
                }
            }

            // An interval or partition filter can omit the original. Keep the
            // direct cause blocked and conservatively withhold the next window.
            foreach (var (id, evt) in _corrections)
                if (!linked.Contains(id) && evt.Payload is TradeAmendment change)
                    AddWindow(evt, change.Symbol, change.Timestamp);
        }

        private void AddWindow(MarketEvent evt, string symbol, DateTimeOffset at)
        {
            var time = at.UtcTicks;
            var key = (evt.Source, symbol, time / OrderFlowStatistics.Window.Ticks);
            if (!_byTime.TryGetValue(key, out var reports))
                _byTime.Add(key, reports = []);
            reports.Add(new Report(time, evt.ReceivedAtUtc, evt.ReceivedAtMonotonic));
        }

        private static bool After(Report report, MarketEvent evt) =>
            evt.ReceivedAtUtc != default && (report.Received > evt.ReceivedAtUtc ||
                report.Received == evt.ReceivedAtUtc && evt.ReceivedAtMonotonic > 0 &&
                report.Monotonic > evt.ReceivedAtMonotonic);

        public bool Affects(MarketEvent evt, OrderFlowStatistics flow)
        {
            if (flow.CauseId is { } cause && _causes.TryGetValue((evt.Source, flow.Symbol, cause), out var trigger) &&
                !After(trigger, evt))
                return true;
            var end = flow.Timestamp.UtcTicks;
            var start = end - OrderFlowStatistics.Window.Ticks;
            for (var bucket = start / OrderFlowStatistics.Window.Ticks; bucket <= end / OrderFlowStatistics.Window.Ticks; bucket++)
            {
                if (!_byTime.TryGetValue((evt.Source, flow.Symbol, bucket), out var reports))
                    continue;
                foreach (var report in reports)
                {
                    if (report.Time < start || report.Time > end)
                        continue;
                    // A late report cannot contaminate a known earlier receipt.
                    if (After(report, evt))
                        continue;
                    return true;
                }
            }
            return false;
        }
    }
}
