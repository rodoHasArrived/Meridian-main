using System.Text.Json;
using Meridian.Application.Monitoring;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Api;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Collectors;
using Meridian.Identity.Auth;
using Meridian.Storage.Policies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Extension methods for registering live data API endpoints.
/// Provides access to collected real-time market data (trades, quotes, order book, order flow).
/// </summary>
public static class LiveDataEndpoints
{
    /// <summary>Prints carried with a selected symbol; the most the collector keeps and the screen charts.</summary>
    private const int MarketDetailTradeLimit = 200;

    /// <summary>Order-book levels per side carried with a selected symbol.</summary>
    private const int MarketDetailBookLevels = 10;

    // Kestrel leaves %2F escaped inside route values. Only decode a single pair
    // separator in a market identifier. Storage paths use a separate filename codec.
    internal static string DecodeMarketSymbol(string symbol)
    {
        var decoded = symbol.Replace("%2F", "/", StringComparison.OrdinalIgnoreCase);
        return JsonlStoragePolicy.IsMarketPair(decoded) ? decoded : symbol;
    }

    /// <summary>
    /// Maps all live data API endpoints.
    /// </summary>
    public static void MapLiveDataEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var group = app.MapGroup("").WithTags("Live Data");

        // GET /api/data/trades/{symbol} — recent trades for a symbol
        group.MapGet(UiApiRoutes.DataTrades, (string symbol, int? limit, HttpContext ctx) =>
        {
            symbol = DecodeMarketSymbol(symbol);
            var tradeCollector = ctx.RequestServices.GetService<TradeDataCollector>();
            if (tradeCollector is null)
            {
                return Results.Json(
                    new { error = "Trade collector not available", symbol },
                    jsonOptions,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var response = BuildTradesResponse(tradeCollector, symbol, limit ?? 50);

            return Results.Json(response, jsonOptions);
        })
        .WithName("GetTrades").RequirePermission(UserPermission.ViewMarketData)
        .Produces(200)
        .Produces(503);

        // GET /api/data/quotes/{symbol} — latest quote for a symbol
        group.MapGet(UiApiRoutes.DataQuotes, (string symbol, HttpContext ctx) =>
        {
            symbol = DecodeMarketSymbol(symbol);
            var quoteCollector = ctx.RequestServices.GetService<QuoteCollector>();
            if (quoteCollector is null)
            {
                return Results.Json(
                    new { error = "Quote collector not available", symbol },
                    jsonOptions,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var sessionStats = ctx.RequestServices.GetService<SessionStatsCollector>();

            var capturedAt = DateTimeOffset.UtcNow;
            quoteCollector.TryGet(symbol, out var bbo);
            var response = new QuotesResponse(
                Symbol: symbol,
                Quote: ToQuoteDto(bbo, ctx.RequestServices.GetService<TradeDataCollector>(), sessionStats),
                Timestamp: capturedAt);

            return Results.Json(response, jsonOptions);
        })
        .WithName("GetQuotes").RequirePermission(UserPermission.ViewMarketData)
        .Produces(200)
        .Produces(503);

        // GET /api/data/quotes-snapshot — latest BBO (and last trade) for every tracked symbol
        // in a single request. Optional ?symbols=AAPL,MSFT filters the result.
        group.MapGet(UiApiRoutes.DataQuotesSnapshot, (HttpContext ctx, string? symbols) =>
        {
            var response = TryBuildQuotesSnapshotResponse(ctx.RequestServices, symbols);
            if (response is null)
            {
                return Results.Json(
                    new { error = "Quote collector not available" },
                    jsonOptions,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            return Results.Json(response, jsonOptions);
        })
        .WithName("GetQuotesSnapshot").RequirePermission(UserPermission.ViewMarketData)
        .Produces(200)
        .Produces(503);

        // GET /api/data/orderbook/{symbol} — full order book snapshot
        group.MapGet(UiApiRoutes.DataOrderbook, (string symbol, int? levels, HttpContext ctx) =>
        {
            symbol = DecodeMarketSymbol(symbol);
            var depthCollector = ctx.RequestServices.GetService<MarketDepthCollector>();
            if (depthCollector is null)
            {
                return Results.Json(
                    new { error = "Depth collector not available", symbol },
                    jsonOptions,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var response = BuildOrderBookResponse(depthCollector, symbol, levels ?? 10);

            return Results.Json(response, jsonOptions);
        })
        .WithName("GetOrderBook").RequirePermission(UserPermission.ViewMarketData)
        .Produces(200)
        .Produces(503);

        // GET /api/data/l3-orderbook/{symbol} — L3 order-book snapshot derived from order lifecycle events
        group.MapGet(UiApiRoutes.DataL3Orderbook, (string symbol, int? levels, HttpContext ctx) =>
        {
            symbol = DecodeMarketSymbol(symbol);
            var l3Collector = ctx.RequestServices.GetService<L3OrderBookCollector>();
            if (l3Collector is null)
            {
                return Results.Json(
                    new { error = "L3 order book collector not available", symbol },
                    jsonOptions,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var snapshot = l3Collector.GetCurrentSnapshot(symbol);
            if (snapshot is null)
            {
                return Results.Json(new OrderBookResponse(
                    Symbol: symbol,
                    Timestamp: DateTimeOffset.UtcNow,
                    Bids: Array.Empty<OrderBookLevelDto>(),
                    Asks: Array.Empty<OrderBookLevelDto>(),
                    MidPrice: null,
                    Imbalance: null,
                    MarketState: "NoData",
                    SequenceNumber: 0,
                    IsStale: false,
                    StreamId: null,
                    Venue: null), jsonOptions);
            }

            var maxLevels = levels ?? 10;

            var bids = snapshot.Bids
                .Take(maxLevels)
                .Select(l => new OrderBookLevelDto(
                    Side: l.Side.ToString(),
                    Level: l.Level,
                    Price: l.Price,
                    Size: l.Size,
                    MarketMaker: l.MarketMaker))
                .ToList();

            var asks = snapshot.Asks
                .Take(maxLevels)
                .Select(l => new OrderBookLevelDto(
                    Side: l.Side.ToString(),
                    Level: l.Level,
                    Price: l.Price,
                    Size: l.Size,
                    MarketMaker: l.MarketMaker))
                .ToList();

            var response = new OrderBookResponse(
                Symbol: symbol,
                Timestamp: snapshot.Timestamp,
                Bids: bids,
                Asks: asks,
                MidPrice: snapshot.MidPrice,
                Imbalance: snapshot.Imbalance,
                MarketState: "L3",
                SequenceNumber: snapshot.SequenceNumber,
                IsStale: false,
                StreamId: snapshot.StreamId,
                Venue: snapshot.Venue);

            return Results.Json(response, jsonOptions);
        })
        .WithName("GetL3OrderBook").RequirePermission(UserPermission.ViewMarketData)
        .Produces(200)
        .Produces(503);

        // GET /api/data/bbo/{symbol} — best bid/offer
        group.MapGet(UiApiRoutes.DataBbo, (string symbol, HttpContext ctx) =>
        {
            symbol = DecodeMarketSymbol(symbol);
            var quoteCollector = ctx.RequestServices.GetService<QuoteCollector>();
            if (quoteCollector is null)
            {
                return Results.Json(
                    new { error = "Quote collector not available", symbol },
                    jsonOptions,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            if (!quoteCollector.TryGet(symbol, out var bbo) || bbo is null)
            {
                return Results.Json(
                    new { error = "No quote data available", symbol },
                    jsonOptions,
                    statusCode: StatusCodes.Status404NotFound);
            }

            var response = new BboResponse(
                Symbol: bbo.Symbol,
                Timestamp: bbo.Timestamp,
                BidPrice: bbo.BidPrice,
                BidSize: bbo.BidSize,
                AskPrice: bbo.AskPrice,
                AskSize: bbo.AskSize,
                MidPrice: bbo.MidPrice,
                Spread: bbo.Spread,
                SequenceNumber: bbo.SequenceNumber,
                StreamId: bbo.StreamId,
                Venue: bbo.Venue,
                Origin: bbo.Origin,
                IsProviderSequence: bbo.IsProviderSequence);

            return Results.Json(response, jsonOptions);
        })
        .WithName("GetBbo").RequirePermission(UserPermission.ViewMarketData)
        .Produces(200)
        .Produces(404)
        .Produces(503);

        // GET /api/data/orderflow/{symbol} — order flow statistics
        group.MapGet(UiApiRoutes.DataOrderflow, (string symbol, HttpContext ctx) =>
        {
            symbol = DecodeMarketSymbol(symbol);
            var tradeCollector = ctx.RequestServices.GetService<TradeDataCollector>();
            if (tradeCollector is null)
            {
                return Results.Json(
                    new { error = "Trade collector not available", symbol },
                    jsonOptions,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var stats = tradeCollector.GetOrderFlowSnapshot(symbol);
            if (stats is null)
            {
                return Results.Json(
                    new { error = "No order flow data available", symbol },
                    jsonOptions,
                    statusCode: StatusCodes.Status404NotFound);
            }

            var response = new OrderFlowResponse(
                Symbol: stats.Symbol,
                Timestamp: stats.Timestamp,
                BuyVolume: stats.BuyVolume,
                SellVolume: stats.SellVolume,
                UnknownVolume: stats.UnknownVolume,
                VWAP: stats.VWAP,
                Imbalance: stats.Imbalance,
                TradeCount: stats.TradeCount,
                SequenceNumber: stats.SequenceNumber,
                StreamId: stats.StreamId,
                Venue: stats.Venue);

            return Results.Json(response, jsonOptions);
        })
        .WithName("GetOrderFlow").RequirePermission(UserPermission.ViewMarketData)
        .Produces(200)
        .Produces(404)
        .Produces(503);

        // GET /api/data/health — live data health overview
        group.MapGet(UiApiRoutes.DataHealth, (HttpContext ctx) =>
        {
            var quoteCollector = ctx.RequestServices.GetService<QuoteCollector>();
            var depthCollector = ctx.RequestServices.GetService<MarketDepthCollector>();
            var pipeline = ctx.RequestServices.GetService<EventPipeline>();

            var collectorsAvailable = quoteCollector is not null || depthCollector is not null;

            // Gather quote state
            var quoteSnapshot = quoteCollector?.Snapshot();
            var symbolsWithQuotes = quoteSnapshot?.Values.Count(q => q.HasBid || q.HasAsk) ?? 0;

            // Gather depth state
            var depthSymbols = depthCollector?.GetTrackedSymbols() ?? Array.Empty<string>();
            var symbolsWithDepth = depthSymbols.Count;

            // Pipeline stats
            var pipelineStats = LivePipelineRegistry.Process.Current?.Statistics() ?? pipeline?.GetStatistics();

            // Per-symbol health
            var allSymbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (quoteSnapshot is not null)
            {
                foreach (var sym in quoteSnapshot.Keys)
                    allSymbols.Add(sym);
            }
            foreach (var sym in depthSymbols)
                allSymbols.Add(sym);

            var symbolHealth = new List<SymbolDataHealthDto>();
            foreach (var sym in allSymbols.OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
            {
                var latest = quoteSnapshot?.GetValueOrDefault(sym);
                var hasQuotes = latest is { HasBid: true } or { HasAsk: true };
                var hasDepth = depthSymbols.Contains(sym);
                var isDepthStale = depthCollector?.IsSymbolStreamStale(sym) ?? false;

                DateTimeOffset? lastQuoteTs = latest?.Timestamp;

                DateTimeOffset? lastBookTs = null;
                if (hasDepth)
                {
                    var snap = depthCollector!.GetCurrentSnapshot(sym);
                    lastBookTs = snap?.Timestamp;
                }

                symbolHealth.Add(new SymbolDataHealthDto(
                    Symbol: sym,
                    HasQuotes: hasQuotes,
                    HasDepth: hasDepth,
                    IsDepthStale: isDepthStale,
                    LastQuoteTimestamp: lastQuoteTs,
                    LastOrderBookTimestamp: lastBookTs));
            }

            var response = new LiveDataHealthResponse(
                Timestamp: DateTimeOffset.UtcNow,
                CollectorsAvailable: collectorsAvailable,
                SymbolsWithQuotes: symbolsWithQuotes,
                SymbolsWithDepth: symbolsWithDepth,
                PipelinePublished: pipelineStats?.PublishedCount ?? 0,
                PipelineDropped: pipelineStats?.DroppedCount ?? 0,
                PipelineConsumed: pipelineStats?.ConsumedCount ?? 0,
                PipelineQueueSize: pipelineStats?.CurrentQueueSize ?? 0,
                PipelineUtilization: pipelineStats?.QueueUtilization ?? 0,
                Symbols: symbolHealth);

            return Results.Json(response, jsonOptions);
        })
        .WithName("GetDataHealth").RequireAnyPermission(UserPermission.ViewMarketData, UserPermission.ViewDiagnostics)
        .Produces(200);
    }

    /// <summary>
    /// Builds the shared quotes snapshot payload used by the REST endpoint and the
    /// workstation SSE stream. Returns null when the quote collector is unavailable.
    /// </summary>
    internal static QuotesSnapshotResponse? TryBuildQuotesSnapshotResponse(
        IServiceProvider services,
        string? symbols,
        string? detailSymbol = null)
    {
        var quoteCollector = services.GetService<QuoteCollector>();
        if (quoteCollector is null)
        {
            return null;
        }

        var tradeCollector = services.GetService<TradeDataCollector>();
        var sessionStats = services.GetService<SessionStatsCollector>();
        // Date the snapshot before reading any symbol. A slow, older HTTP poll
        // must not overrule a later stream snapshot just because it finished last.
        var capturedAt = DateTimeOffset.UtcNow;
        var snapshot = quoteCollector.Snapshot();

        HashSet<string>? filter = null;
        if (!string.IsNullOrWhiteSpace(symbols))
        {
            filter = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in symbols.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (part.Length > 0)
                    filter.Add(part);
            }
        }

        var items = new List<QuotesSnapshotItem>(snapshot.Count);
        foreach (var (symbol, bbo) in snapshot)
        {
            if (filter is not null && !filter.Contains(symbol))
                continue;

            var (last, session) = QuoteContext(bbo, tradeCollector, sessionStats);

            items.Add(new QuotesSnapshotItem(
                Symbol: bbo.Symbol,
                Timestamp: bbo.Timestamp,
                BidPrice: bbo.BidPrice,
                BidSize: bbo.BidSize,
                AskPrice: bbo.AskPrice,
                AskSize: bbo.AskSize,
                MidPrice: bbo.MidPrice,
                Spread: bbo.Spread,
                LastPrice: last?.Price,
                LastSize: last?.Quantity,
                LastTradeTimestamp: last?.Timestamp,
                SequenceNumber: bbo.SequenceNumber,
                StreamId: bbo.StreamId,
                Venue: bbo.Venue,
                Session: ToSessionDto(session),
                Origin: bbo.Origin,
                IsProviderSequence: bbo.IsProviderSequence));
        }

        items.Sort(static (a, b) => string.Compare(a.Symbol, b.Symbol, StringComparison.OrdinalIgnoreCase));

        return new QuotesSnapshotResponse(
            Timestamp: capturedAt,
            Count: items.Count,
            Quotes: items,
            Detail: detailSymbol is null
                ? null
                : TryBuildMarketDetail(services, detailSymbol, capturedAt, snapshot.GetValueOrDefault(detailSymbol)));
    }

    /// <summary>
    /// Reads one symbol's trades and book beside the quote the same snapshot already holds. Returns
    /// null when either collector is unavailable, so a client keeps using the REST routes, which
    /// report what is missing.
    /// </summary>
    private static MarketDetailSnapshot? TryBuildMarketDetail(
        IServiceProvider services,
        string symbol,
        DateTimeOffset capturedAt,
        BboQuotePayload? bbo)
    {
        var tradeCollector = services.GetService<TradeDataCollector>();
        var depthCollector = services.GetService<MarketDepthCollector>();
        if (tradeCollector is null || depthCollector is null)
        {
            return null;
        }

        return new MarketDetailSnapshot(
            Symbol: symbol,
            Timestamp: capturedAt,
            Quote: new QuotesResponse(symbol, ToQuoteDto(bbo, tradeCollector, services.GetService<SessionStatsCollector>()), capturedAt),
            Trades: BuildTradesResponse(tradeCollector, symbol, MarketDetailTradeLimit),
            OrderBook: BuildOrderBookResponse(depthCollector, symbol, MarketDetailBookLevels));
    }

    private static TradesResponse BuildTradesResponse(TradeDataCollector tradeCollector, string symbol, int limit)
    {
        // Date the read, not the end of DTO conversion. A concurrent correction
        // could already have reached the quotes snapshot by then.
        var capturedAt = DateTimeOffset.UtcNow;
        var recentTrades = tradeCollector.GetRecentTrades(symbol, limit);

        var tradeDtos = new List<TradeDataResponse>(recentTrades.Count);
        foreach (var t in recentTrades)
        {
            tradeDtos.Add(new TradeDataResponse(
                Symbol: t.Symbol,
                Timestamp: t.Timestamp,
                Price: t.Price,
                Size: t.Quantity,
                Aggressor: t.Aggressor.ToString(),
                SequenceNumber: t.SequenceNumber,
                StreamId: t.StreamId,
                Venue: t.Venue,
                Origin: t.Origin,
                ExactSize: t.ExactSize)
            {
                ArrivalId = t.ArrivalId
            });
        }

        return new TradesResponse(
            Symbol: symbol,
            Trades: tradeDtos,
            Count: tradeDtos.Count,
            Timestamp: capturedAt);
    }

    private static (Trade? Last, SessionStats? Session) QuoteContext(
        BboQuotePayload quote, TradeDataCollector? trades, SessionStatsCollector? sessions) =>
        trades?.GetQuoteContext(quote, sessions) ?? (null, quote.Origin is null ? sessions?.TryGet(quote.Symbol) : null);

    private static QuoteDataResponse? ToQuoteDto(BboQuotePayload? bbo, TradeDataCollector? trades, SessionStatsCollector? sessionStats)
    {
        if (bbo is null)
        {
            return null;
        }

        return new QuoteDataResponse(
            Symbol: bbo.Symbol,
            Timestamp: bbo.Timestamp,
            BidPrice: bbo.BidPrice,
            BidSize: bbo.BidSize,
            AskPrice: bbo.AskPrice,
            AskSize: bbo.AskSize,
            MidPrice: bbo.MidPrice,
            Spread: bbo.Spread,
            SequenceNumber: bbo.SequenceNumber,
            StreamId: bbo.StreamId,
            Venue: bbo.Venue,
            Session: ToSessionDto(QuoteContext(bbo, trades, sessionStats).Session),
            Origin: bbo.Origin,
            IsProviderSequence: bbo.IsProviderSequence);
    }

    private static OrderBookResponse BuildOrderBookResponse(MarketDepthCollector depthCollector, string symbol, int maxLevels)
    {
        var snapshot = depthCollector.GetCurrentSnapshot(symbol);
        if (snapshot is null)
        {
            return new OrderBookResponse(
                Symbol: symbol,
                Timestamp: DateTimeOffset.UtcNow,
                Bids: Array.Empty<OrderBookLevelDto>(),
                Asks: Array.Empty<OrderBookLevelDto>(),
                MidPrice: null,
                Imbalance: null,
                MarketState: "NoData",
                SequenceNumber: 0,
                IsStale: false,
                StreamId: null,
                Venue: null);
        }

        return new OrderBookResponse(
            Symbol: symbol,
            Timestamp: snapshot.Timestamp,
            Bids: ToLevelDtos(snapshot.Bids, maxLevels),
            Asks: ToLevelDtos(snapshot.Asks, maxLevels),
            MidPrice: snapshot.MidPrice,
            Imbalance: snapshot.Imbalance,
            MarketState: snapshot.MarketState.ToString(),
            SequenceNumber: snapshot.SequenceNumber,
            IsStale: depthCollector.IsSymbolStreamStale(symbol),
            StreamId: snapshot.StreamId,
            Venue: snapshot.Venue);
    }

    private static List<OrderBookLevelDto> ToLevelDtos(IEnumerable<OrderBookLevel> levels, int maxLevels) => levels
        .Take(maxLevels)
        .Select(static l => new OrderBookLevelDto(
            Side: l.Side.ToString(),
            Level: l.Level,
            Price: l.Price,
            Size: l.Size,
            MarketMaker: l.MarketMaker))
        .ToList();

    private static SessionStatsDto? ToSessionDto(Meridian.Contracts.Domain.Models.SessionStats? stats)
    {
        if (stats is null)
            return null;
        return new SessionStatsDto(
            SessionDate: stats.SessionDate.ToString("yyyy-MM-dd"),
            Open: stats.Open,
            High: stats.High,
            Low: stats.Low,
            Last: stats.Last,
            Volume: stats.Volume,
            Vwap: stats.Vwap,
            TradeCount: stats.TradeCount,
            Change: stats.Change,
            ChangePercent: stats.ChangePercent,
            FirstTradeAt: stats.FirstTradeAt,
            LastTradeAt: stats.LastTradeAt);
    }
}
