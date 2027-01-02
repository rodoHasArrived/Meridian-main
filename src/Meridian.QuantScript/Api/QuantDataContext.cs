using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Store;
using Meridian.Domain.Events;
using Meridian.Storage.Backfill;
using Meridian.Storage.Store;

namespace Meridian.QuantScript.Api;

/// <summary>
/// Implements <see cref="IQuantDataContext"/> by delegating to <see cref="JsonlMarketDataStore"/>.
/// Returns empty series (no exception) when no data is found for a symbol/date range.
/// </summary>
public sealed class QuantDataContext(
    JsonlMarketDataStore store,
    ILogger<QuantDataContext> logger,
    Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService? securityMasterQuery = null) : IQuantDataContext
{
    public async Task<PriceSeries> PricesAsync(
        string symbol, DateOnly from, DateOnly to, CancellationToken ct = default)
        => await PricesAsync(symbol, from, to, null!, ct);

    public async Task<PriceSeries> PricesAsync(
        string symbol, DateOnly from, DateOnly to, string? provider, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        var fromUtc = new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var toUtc = new DateTimeOffset(to.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        var query = new MarketDataQuery(
            Symbol: new Contracts.Domain.SymbolId(symbol),
            From: fromUtc,
            To: toUtc,
            EventType: MarketEventType.HistoricalBar,
            Source: string.IsNullOrWhiteSpace(provider) ? null : provider);

        var bars = new List<PriceBar>();
        // A scheduled backfill and another load can both have stored one source's bar. An identical
        // copy is one observation; anything else is returned as stored.
        var seen = new HashSet<(string Source, HistoricalPriceBasis Basis, PriceBar Bar)>();
        // Only downloads finished before the bars are read: a later one names values not read here.
        var downloads = new SeriesDownloads(store.RootPath, DateTimeOffset.UtcNow);
        var stored = new List<MarketEvent>();
        await foreach (var evt in store.QueryAsync(query, ct))
            stored.Add(evt);
        var selected = await HistoricalBarVersions.SelectAsync(stored, downloads, ct);
        foreach (var source in selected.GroupBy(static evt => evt.Source, StringComparer.OrdinalIgnoreCase))
        {
            if (HistoricalBarVersions.ProjectionProblem(source.Select(static evt => evt.Payload).OfType<HistoricalBar>()
                .Where(bar => bar.SessionDate >= from && bar.SessionDate <= to)) is { } problem)
                throw new InvalidDataException(problem);
        }
        foreach (var evt in selected)
        {
            if (evt.Payload is HistoricalBar bar &&
                bar.SessionDate >= from && bar.SessionDate <= to)
            {
                var price = new PriceBar(bar.SessionDate, bar.Open, bar.High, bar.Low, bar.Close, bar.Volume)
                { ExactVolume = bar.ExactVolume, VolumeStatus = bar.VolumeStatus };
                if (seen.Add((evt.Source.ToUpperInvariant(), bar.PriceBasis, price)))
                    bars.Add(price);
            }
        }

        if (bars.Count == 0)
        {
            logger.LogWarning("No price data found for {Symbol} from {From} to {To}", symbol, from, to);
            await LogSecMasterHintAsync(symbol, ct).ConfigureAwait(false);
        }

        var repeated = bars.Count - bars.Select(bar => bar.Date).Distinct().Count();
        if (repeated > 0)
        {
            logger.LogWarning(
                "{Symbol} has {Repeated} sessions stored more than once with different sources or values; pass a provider to read one source",
                symbol, repeated);
        }

        bars.Sort((a, b) => a.Date.CompareTo(b.Date));
        return new PriceSeries(symbol, bars);
    }

    public async Task<IReadOnlyList<ScriptTrade>> TradesAsync(
        string symbol, DateOnly date, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        var fromUtc = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var toUtc = fromUtc.AddDays(1);

        var query = new MarketDataQuery(
            Symbol: new Contracts.Domain.SymbolId(symbol),
            From: fromUtc,
            To: toUtc,
            EventType: MarketEventType.Trade);

        // This research API exposes a restated UTC day. An Alpaca amendment in the
        // same Eastern session may lie on an adjacent UTC date.
        var lifecycle = new TradeLifecycle();
        var amendments = query with
        {
            EventType = MarketEventType.TradeAmendment,
            From = date == DateOnly.MinValue ? fromUtc : fromUtc.AddDays(-1),
            To = date.DayNumber >= DateOnly.MaxValue.DayNumber - 1 ? toUtc : toUtc.AddDays(1)
        };
        await foreach (var item in store.QueryAsync(amendments, ct))
            if (item.Payload is TradeAmendment change)
                lifecycle.Add(item.Source, change, item.ReceivedAtUtc);

        var trades = new RestatedTradeDay<ScriptTrade>(lifecycle, static t =>
            new ScriptTrade(t.Timestamp, t.Price, t.Quantity, t.Aggressor.ToString())
            {
                ExactSize = t.ExactSize,
                NanosecondRemainder = t.Origin?.NanosecondRemainder
            });
        // Legacy files can timestamp the envelope by receipt. Include both
        // adjacent UTC partitions, then select exactly this execution day.
        var originals = amendments with { EventType = MarketEventType.Trade };
        await foreach (var evt in store.QueryAsync(originals, ct))
            if (evt.Payload is Trade original && original.Timestamp >= fromUtc && original.Timestamp < toUtc)
                trades.Add(evt);
        return trades.InExecutionOrder(ct).ToArray();
    }

    public async Task<ScriptOrderBook?> OrderBookAsync(
        string symbol, DateTimeOffset timestamp, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        var window = TimeSpan.FromSeconds(1);
        var query = new MarketDataQuery(
            Symbol: new Contracts.Domain.SymbolId(symbol),
            From: timestamp - window,
            To: timestamp + window,
            EventType: MarketEventType.L2Snapshot);

        MarketEvent? closest = null;
        TimeSpan minDiff = TimeSpan.MaxValue;
        await foreach (var evt in store.QueryAsync(query, ct))
        {
            var diff = (evt.Timestamp - timestamp).Duration();
            if (diff < minDiff)
            { minDiff = diff; closest = evt; }
        }

        if (closest?.Payload is Contracts.Domain.Models.LOBSnapshot snap)
        {
            var bids = snap.Bids?.Select(static level => (level.Price, level.Size)).ToArray() ?? [];
            var asks = snap.Asks?.Select(static level => (level.Price, level.Size)).ToArray() ?? [];
            return new ScriptOrderBook(closest.Timestamp, bids, asks);
        }
        return null;
    }

    private async Task LogSecMasterHintAsync(string symbol, CancellationToken ct)
    {
        if (securityMasterQuery is null)
            return;
        try
        {
            var detail = await securityMasterQuery.GetByIdentifierAsync(
                SecurityIdentifierKind.Ticker, symbol, null, ct)
                .ConfigureAwait(false);

            if (detail is null)
                logger.LogWarning(
                    "Symbol {Symbol} is not registered in the Security Master. " +
                    "Verify the ticker spelling. " +
                    "Use Data.SecMaster(symbol) inside a script to query registered identifiers.",
                    symbol);
            else
                logger.LogDebug(
                    "Security Master: {Symbol} is known ({DisplayName}, {AssetClass}) but no price data was stored for the requested date range.",
                    symbol, detail.DisplayName, detail.AssetClass);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Security Master hint lookup failed for {Symbol}", symbol);
        }
    }

    /// <inheritdoc />
    public async Task<SecurityDetailDto?> SecMasterAsync(string symbol, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);

        if (securityMasterQuery is null)
            return null;

        try
        {
            return await securityMasterQuery.GetByIdentifierAsync(
                SecurityIdentifierKind.Ticker, symbol, provider: null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Security Master lookup failed for symbol {Symbol}", symbol);
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CorporateActionDto>> CorporateActionsAsync(
        string symbol, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);

        if (securityMasterQuery is null)
            return [];

        try
        {
            var detail = await securityMasterQuery.GetByIdentifierAsync(
                SecurityIdentifierKind.Ticker, symbol, provider: null, ct).ConfigureAwait(false);

            if (detail is null)
                return [];

            return await securityMasterQuery.GetEffectiveCorporateActionsAsync(detail.SecurityId, DateTimeOffset.UtcNow, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Corporate actions lookup failed for symbol {Symbol}", symbol);
            return [];
        }
    }

    public async Task<SecurityDetailDto> CanonicalSecurityMasterAsync(
        string symbol, DateTimeOffset effectiveThroughUtc, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        if (securityMasterQuery is null)
            throw new InvalidOperationException("Canonical replay requires a configured Security Master.");
        return await securityMasterQuery.GetByIdentifierAsync(
            SecurityIdentifierKind.Ticker, symbol, null, ct, effectiveThroughUtc).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Canonical replay requires a mastered security for '{symbol}'.");
    }

    public async Task<IReadOnlyList<CorporateActionDto>> CanonicalCorporateActionsAsync(
        string symbol, Guid expectedSecurityId, DateTimeOffset effectiveThroughUtc, CancellationToken ct = default)
    {
        var security = await CanonicalSecurityMasterAsync(symbol, effectiveThroughUtc, ct).ConfigureAwait(false);
        if (security.SecurityId != expectedSecurityId)
            throw new InvalidOperationException("Security identity changed while preparing canonical replay.");
        return await securityMasterQuery!.GetCorporateActionsIncludingMergedAsync(expectedSecurityId, ct).ConfigureAwait(false);
    }
}
