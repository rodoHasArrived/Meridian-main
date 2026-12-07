using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.DataSources;
using Meridian.Infrastructure.Http;
using Serilog;

namespace Meridian.Infrastructure.Adapters.Alpaca;

/// <summary>
/// Historical data provider using Alpaca Markets Data API v2.
/// Provides daily and intraday OHLCV bars with split/dividend adjustments,
/// as well as tick-level quotes (NBBO), trades, and auction data.
/// Coverage: US equities, ETFs.
/// Extends BaseHistoricalDataProvider for common functionality including:
/// - HTTP resilience (retry, circuit breaker)
/// - Rate limit tracking with IRateLimitAwareProvider
/// - Centralized error handling
/// </summary>
[DataSource("alpaca", "Alpaca Markets", DataSourceType.Historical, DataSourceCategory.Broker,
    Priority = 5, Description = "Daily and intraday OHLCV bars with split/dividend adjustments for US equities")]
[ImplementsAdr("ADR-001", "Alpaca historical data provider implementation")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
[ImplementsAdr("ADR-005", "Attribute-based provider discovery")]
[RequiresCredential("ALPACA_KEY_ID",
    EnvironmentVariables = new[] { "ALPACA_KEY_ID", "APCA_API_KEY_ID", "ALPACA__KEYID" },
    DisplayName = "API Key ID",
    Description = "Alpaca API key ID from https://app.alpaca.markets/brokerage/papers")]
[RequiresCredential("ALPACA_SECRET_KEY",
    EnvironmentVariables = new[] { "ALPACA_SECRET_KEY", "APCA_API_SECRET_KEY", "ALPACA__SECRETKEY" },
    DisplayName = "API Secret Key",
    Description = "Alpaca API secret key from https://app.alpaca.markets/brokerage/papers")]
public sealed partial class AlpacaHistoricalDataProvider : BaseHistoricalDataProvider
{
    private const string BaseUrl = "https://data.alpaca.markets/v2/stocks";
    // Largest page Alpaca serves for quotes and trades.
    private const int MaxPageSize = 10000;
    private const string EnvKeyId = "ALPACA_KEY_ID";
    private const string EnvSecretKey = "ALPACA_SECRET_KEY";

    private readonly string? _keyId;
    private readonly string? _secretKey;
    private readonly string _feed;
    private readonly string _adjustment;
    private readonly int _priority;
    private readonly int _maxRequestsPerWindow = 200; // default; overridden by constructor parameter


    public override string Name => "alpaca";

    /// <summary>Bars differ by feed (IEX vs SIP) and by adjustment, so both identify the dataset.</summary>
    public override string CoverageFeed => $"{_feed}:{_adjustment}";
    public override string DisplayName => "Alpaca Markets";
    public override string Description => "Daily and intraday OHLCV bars with split/dividend adjustments for US equities.";
    protected override string HttpClientName => HttpClientNames.AlpacaHistorical;



    public override int Priority => RuntimeOptions?.Priority ?? _priority;
    public override TimeSpan RateLimitDelay => TimeSpan.FromMinutes(1) / (RuntimeOptions?.Requests ?? _maxRequestsPerWindow);
    public override int MaxRequestsPerWindow => RuntimeOptions?.Requests ?? _maxRequestsPerWindow;
    internal string HistoricalFeed => _feed;
    internal string HistoricalAdjustment => _adjustment;
    public override TimeSpan RateLimitWindow => TimeSpan.FromMinutes(1);

    /// <summary>
    /// Alpaca supports all data types: adjusted bars, intraday, quotes, trades, and auctions.
    /// </summary>
    public override HistoricalDataCapabilities Capabilities { get; } = HistoricalDataCapabilities.FullFeatured;


    /// <summary>
    /// Creates a new Alpaca historical data provider.
    /// </summary>
    /// <param name="keyId">API Key ID (falls back to ALPACA_KEY_ID env var).</param>
    /// <param name="secretKey">API Secret Key (falls back to ALPACA_SECRET_KEY env var).</param>
    /// <param name="feed">Data feed: "iex", "sip", "delayed_sip", "boats", "overnight", or "otc".</param>
    /// <param name="adjustment">Price adjustment: "raw", "split", "dividend", "spin-off", "all", or a comma-separated combination.</param>
    /// <param name="priority">Priority in fallback chain (lower = tried first).</param>
    /// <param name="rateLimitPerMinute">Maximum requests per minute.</param>
    /// <param name="httpClient">Optional HTTP client instance.</param>
    /// <param name="log">Optional logger instance.</param>
    public AlpacaHistoricalDataProvider(
        string? keyId = null,
        string? secretKey = null,
        string feed = "iex",
        string adjustment = "all",
        int priority = 5,
        int rateLimitPerMinute = 200,
        HttpClient? httpClient = null,
        ILogger? log = null)
        : base(httpClient, log, runtimeOptions: new BackfillProviderRuntimeOptions(priority, rateLimitPerMinute, TimeSpan.FromMinutes(1)))
    {
        _keyId = keyId ?? Environment.GetEnvironmentVariable(EnvKeyId);
        _secretKey = secretKey ?? Environment.GetEnvironmentVariable(EnvSecretKey);
        _feed = ValidateFeed(feed);
        _adjustment = ValidateAdjustment(adjustment);
        _priority = priority;
        _maxRequestsPerWindow = rateLimitPerMinute;

        ConfigureHttpClient();
    }

    private void ConfigureHttpClient()
    {
        if (!string.IsNullOrEmpty(_keyId) && !string.IsNullOrEmpty(_secretKey))
        {
            Http.DefaultRequestHeaders.Add("APCA-API-KEY-ID", _keyId);
            Http.DefaultRequestHeaders.Add("APCA-API-SECRET-KEY", _secretKey);
        }
        Http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    private static string ValidateFeed(string feed)
    {
        return feed.ToLowerInvariant() switch
        {
            "iex" or "sip" or "delayed_sip" or "boats" or "overnight" or "otc" => feed.ToLowerInvariant(),
            _ => throw new ArgumentException($"Invalid feed '{feed}'. Must be 'iex', 'sip', 'delayed_sip', 'boats', 'overnight', or 'otc'.", nameof(feed))
        };
    }

    private static string ValidateAdjustment(string adjustment)
    {
        var normalized = adjustment.ToLowerInvariant();
        var parts = normalized.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            throw new ArgumentException("Alpaca adjustment must not be empty.", nameof(adjustment));
        }

        foreach (var part in parts)
        {
            _ = part switch
            {
                "raw" or "split" or "dividend" or "spin-off" or "all" => part,
                _ => throw new ArgumentException($"Invalid adjustment '{adjustment}'. Must contain only 'raw', 'split', 'dividend', 'spin-off', or 'all'.", nameof(adjustment))
            };
        }

        return normalized switch
        {
            _ when parts.Contains("raw") && parts.Length > 1
                => throw new ArgumentException("'raw' cannot be combined with other Alpaca adjustments.", nameof(adjustment)),
            _ when parts.Contains("all") && parts.Length > 1
                => throw new ArgumentException("'all' cannot be combined with other Alpaca adjustments.", nameof(adjustment)),
            _ => string.Join(',', parts)
        };
    }

    private HistoricalPriceBasis RequestedPriceBasis => _adjustment switch
    {
        "raw" => HistoricalPriceBasis.Raw,
        "split" => HistoricalPriceBasis.SplitAdjusted,
        "dividend" => HistoricalPriceBasis.DividendAdjusted,
        "all" => HistoricalPriceBasis.FullyAdjusted,
        _ when _adjustment.Split(',').Contains("split") && _adjustment.Split(',').Contains("dividend")
            => HistoricalPriceBasis.FullyAdjusted,
        // The shared basis vocabulary cannot represent spin-off-only or partial
        // combinations containing spin-offs. Do not label them raw or fully adjusted.
        _ => HistoricalPriceBasis.Unknown
    };

    public override async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(_keyId) || string.IsNullOrEmpty(_secretKey))
        {
            Log.Warning("Alpaca API credentials not configured");
            return false;
        }

        try
        {
            // Quick health check with a known symbol
            var url = $"{BaseUrl}/AAPL/bars?timeframe=1Day&start=2024-01-02&end=2024-01-03&limit=1&feed={_feed}";
            using var response = await ExecuteGetAsync(url, "AAPL", "availability", ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A cancelled probe says nothing about availability; let the caller stop.
            throw;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Alpaca availability check failed");
            return false;
        }
    }

    public override async Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
    {
        var adjustedBars = await GetAdjustedDailyBarsAsync(symbol, from, to, ct).ConfigureAwait(false);
        return adjustedBars.Select(b => b.ToHistoricalBar(preferAdjusted: true)).ToList();
    }

    public override async Task<IReadOnlyList<AdjustedHistoricalBar>> GetAdjustedDailyBarsAsync(string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ValidateSymbol(symbol);

        if (string.IsNullOrEmpty(_keyId) || string.IsNullOrEmpty(_secretKey))
            throw new InvalidOperationException("Alpaca API credentials are required. Set ALPACA_KEY_ID and ALPACA_SECRET_KEY environment variables or provide them in configuration.");

        var normalizedSymbol = NormalizeSymbol(symbol);
        var allBars = new List<AdjustedHistoricalBar>();
        string? nextPageToken = null;
        var pagination = new PaginationCursorGuard("Alpaca");

        do
        {
            pagination.Visit(nextPageToken);

            var url = BuildUrl(normalizedSymbol, from, to, nextPageToken);
            Log.Information("Requesting Alpaca history for {Symbol} ({Url})", symbol, url);

            try
            {
                using var response = await ExecuteGetAsync(url, symbol, "history", ct).ConfigureAwait(false);
                await HandleHttpResponseOrThrowAsync(response, symbol, "bars", ct).ConfigureAwait(false);

                var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var data = DeserializeResponse<AlpacaBarsResponse>(json, symbol);

                if (data?.Bars is null || data.Bars.Count == 0)
                {
                    if (allBars.Count == 0)
                    {
                        Log.Warning("No data returned from Alpaca for {Symbol}", symbol);
                    }
                    break;
                }

                foreach (var bar in data.Bars)
                {
                    if (bar.Timestamp is null)
                        continue;

                    var sessionDate = DateOnly.FromDateTime(bar.Timestamp.Value.UtcDateTime);

                    // Skip if outside requested range
                    if (from.HasValue && sessionDate < from.Value)
                        continue;
                    if (to.HasValue && sessionDate > to.Value)
                        continue;

                    // Validate OHLC using base class helper
                    if (!ValidateOhlc(bar.Open, bar.High, bar.Low, bar.Close, symbol, sessionDate))
                        continue;

                    // Alpaca returns adjusted prices when adjustment is specified
                    var isAdjusted = _adjustment != "raw";

                    allBars.Add(new AdjustedHistoricalBar(
                        Symbol: symbol.ToUpperInvariant(),
                        SessionDate: sessionDate,
                        Open: bar.Open,
                        High: bar.High,
                        Low: bar.Low,
                        Close: bar.Close,
                        Volume: bar.Volume,
                        Source: Name,
                        SequenceNumber: sessionDate.DayNumber,
                        AdjustedOpen: isAdjusted ? bar.Open : null,
                        AdjustedHigh: isAdjusted ? bar.High : null,
                        AdjustedLow: isAdjusted ? bar.Low : null,
                        AdjustedClose: isAdjusted ? bar.Close : null,
                        AdjustedVolume: isAdjusted ? bar.Volume : null,
                        SplitFactor: null,
                        DividendAmount: null,
                        PriceBasis: RequestedPriceBasis,
                        AdjustedPriceBasis: isAdjusted ? RequestedPriceBasis : HistoricalPriceBasis.Unknown
                    ));
                }

                nextPageToken = data.NextPageToken;
            }
            catch (JsonException ex)
            {
                Log.Error(ex, "Failed to parse Alpaca response for {Symbol}", symbol);
                throw new InvalidOperationException($"Failed to parse Alpaca data for {symbol}", ex);
            }

        } while (!string.IsNullOrEmpty(nextPageToken));

        Log.Information("Fetched {Count} bars for {Symbol} from Alpaca", allBars.Count, symbol);
        return allBars.OrderBy(b => b.SessionDate).ToList();
    }


    /// <summary>
    /// Fetch historical NBBO quotes for a single symbol.
    /// </summary>
    public async Task<HistoricalQuotesResult> GetHistoricalQuotesAsync(
        string symbol,
        DateTimeOffset start,
        DateTimeOffset end,
        int? limit = null,
        CancellationToken ct = default)
    {
        return await GetHistoricalQuotesAsync(new[] { symbol }, start, end, limit, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Fetch historical NBBO quotes for multiple symbols.
    /// </summary>
    public async Task<HistoricalQuotesResult> GetHistoricalQuotesAsync(
        IEnumerable<string> symbols,
        DateTimeOffset start,
        DateTimeOffset end,
        int? limit = null,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ValidateCredentials();

        var symbolList = symbols.Select(NormalizeSymbol).ToList();
        ValidateSymbols(symbolList);

        var allQuotes = new List<HistoricalQuote>();
        string? nextPageToken = null;
        var pagination = new PaginationCursorGuard("Alpaca");
        long sequenceNumber = 0;

        do
        {
            pagination.Visit(nextPageToken);

            // Each page asks only for what the limit still allows, so nothing fetched is discarded
            // and the page token returned to the caller continues exactly where the result ends.
            var url = BuildQuotesUrl(symbolList, start, end, RemainingLimit(allQuotes.Count, limit), nextPageToken);
            Log.Information("Requesting Alpaca quotes for {Symbols} ({Url})", string.Join(",", symbolList), url);

            try
            {
                using var response = await ExecuteGetAsync(url, symbolList.First(), "quotes", ct).ConfigureAwait(false);
                await HandleHttpResponseOrThrowAsync(response, symbolList.First(), "quotes", ct).ConfigureAwait(false);

                var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var data = DeserializeResponse<AlpacaQuotesResponse>(json, symbolList.First());

                if (data?.Quotes is null || data.Quotes.Count == 0)
                    break;

                foreach (var kvp in data.Quotes)
                {
                    var sym = kvp.Key;
                    foreach (var quote in kvp.Value)
                    {
                        if (quote.Timestamp is null)
                            continue;

                        allQuotes.Add(new HistoricalQuote(
                            Symbol: sym.ToUpperInvariant(),
                            Timestamp: quote.Timestamp.Value,
                            AskExchange: quote.AskExchange ?? "",
                            AskPrice: quote.AskPrice,
                            AskSize: quote.AskSize,
                            BidExchange: quote.BidExchange ?? "",
                            BidPrice: quote.BidPrice,
                            BidSize: quote.BidSize,
                            Conditions: quote.Conditions?.ToArray(),
                            Tape: quote.Tape,
                            Source: Name,
                            SequenceNumber: sequenceNumber++
                        ));
                    }
                }

                nextPageToken = data.NextPageToken;
            }
            catch (JsonException ex)
            {
                Log.Error(ex, "Failed to parse Alpaca quotes response for {Symbols}", string.Join(",", symbolList));
                throw new InvalidOperationException($"Failed to parse Alpaca quotes data", ex);
            }

            // The caller's limit bounds the result, not just the page size: without this a small
            // limit pages through the whole window a few records at a time.
        } while (!string.IsNullOrEmpty(nextPageToken) && !ReachedLimit(allQuotes.Count, limit));

        Log.Information("Fetched {Count} quotes for {Symbols} from Alpaca", allQuotes.Count, string.Join(",", symbolList));
        var ordered = allQuotes.OrderBy(q => q.Timestamp).ToList();
        if (limit is > 0 && ordered.Count > limit.Value)
            ordered.RemoveRange(limit.Value, ordered.Count - limit.Value);
        // A remaining page token tells the caller the window holds more than was returned.
        return new HistoricalQuotesResult(ordered, nextPageToken, ordered.Count);
    }

    private string BuildQuotesUrl(IReadOnlyList<string> symbols, DateTimeOffset start, DateTimeOffset end, int? limit, string? pageToken)
    {
        var symbolsParam = string.Join(",", symbols);
        var startStr = FormatUtcInstant(start);
        var endStr = FormatUtcInstant(end);

        // Always the multi-symbol route: it keys its results by symbol, while the single-symbol
        // route returns a bare array that the keyed response model cannot read.
        var url = $"{BaseUrl}/quotes?symbols={Uri.EscapeDataString(symbolsParam)}&start={startStr}&end={endStr}&feed={Uri.EscapeDataString(_feed)}";

        if (limit is > 0)
            url += $"&limit={Math.Min(limit.Value, MaxPageSize)}";

        if (!string.IsNullOrEmpty(pageToken))
            url += $"&page_token={Uri.EscapeDataString(pageToken)}";

        return url;
    }



    /// <summary>
    /// Fetch historical trades for a single symbol.
    /// </summary>
    public async Task<HistoricalTradesResult> GetHistoricalTradesAsync(
        string symbol,
        DateTimeOffset start,
        DateTimeOffset end,
        int? limit = null,
        CancellationToken ct = default)
    {
        return await GetHistoricalTradesAsync(new[] { symbol }, start, end, limit, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Fetch historical trades for multiple symbols.
    /// </summary>
    public async Task<HistoricalTradesResult> GetHistoricalTradesAsync(
        IEnumerable<string> symbols,
        DateTimeOffset start,
        DateTimeOffset end,
        int? limit = null,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ValidateCredentials();

        var symbolList = symbols.Select(NormalizeSymbol).ToList();
        ValidateSymbols(symbolList);

        var allTrades = new List<HistoricalTrade>();
        string? nextPageToken = null;
        var pagination = new PaginationCursorGuard("Alpaca");
        long sequenceNumber = 0;

        do
        {
            pagination.Visit(nextPageToken);

            // Each page asks only for what the limit still allows, so nothing fetched is discarded
            // and the page token returned to the caller continues exactly where the result ends.
            var url = BuildTradesUrl(symbolList, start, end, RemainingLimit(allTrades.Count, limit), nextPageToken);
            Log.Information("Requesting Alpaca trades for {Symbols} ({Url})", string.Join(",", symbolList), url);

            try
            {
                using var response = await ExecuteGetAsync(url, symbolList.First(), "trades", ct).ConfigureAwait(false);
                await HandleHttpResponseOrThrowAsync(response, symbolList.First(), "trades", ct).ConfigureAwait(false);

                var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var data = DeserializeResponse<AlpacaTradesResponse>(json, symbolList.First());

                if (data?.Trades is null || data.Trades.Count == 0)
                    break;

                foreach (var kvp in data.Trades)
                {
                    var sym = kvp.Key;
                    foreach (var trade in kvp.Value)
                    {
                        if (trade.Timestamp is null)
                            continue;

                        allTrades.Add(new HistoricalTrade(
                            Symbol: sym.ToUpperInvariant(),
                            Timestamp: trade.Timestamp.Value,
                            Exchange: trade.Exchange ?? "",
                            Price: trade.Price,
                            Size: trade.Size,
                            TradeId: trade.TradeId.ValueKind switch
                            {
                                JsonValueKind.Number => trade.TradeId.GetRawText(),
                                JsonValueKind.String when trade.TradeId.GetString() is { Length: > 0 } id => id,
                                _ => sequenceNumber.ToString(CultureInfo.InvariantCulture)
                            },
                            Conditions: trade.Conditions?.ToArray(),
                            Tape: trade.Tape,
                            Source: Name,
                            SequenceNumber: sequenceNumber++
                        ));
                    }
                }

                nextPageToken = data.NextPageToken;
            }
            catch (JsonException ex)
            {
                Log.Error(ex, "Failed to parse Alpaca trades response for {Symbols}", string.Join(",", symbolList));
                throw new InvalidOperationException($"Failed to parse Alpaca trades data", ex);
            }

            // The caller's limit bounds the result, not just the page size: without this a small
            // limit pages through the whole window a few records at a time.
        } while (!string.IsNullOrEmpty(nextPageToken) && !ReachedLimit(allTrades.Count, limit));

        Log.Information("Fetched {Count} trades for {Symbols} from Alpaca", allTrades.Count, string.Join(",", symbolList));
        var ordered = allTrades.OrderBy(t => t.Timestamp).ToList();
        if (limit is > 0 && ordered.Count > limit.Value)
            ordered.RemoveRange(limit.Value, ordered.Count - limit.Value);
        // A remaining page token tells the caller the window holds more than was returned.
        return new HistoricalTradesResult(ordered, nextPageToken, ordered.Count);
    }

    private string BuildTradesUrl(IReadOnlyList<string> symbols, DateTimeOffset start, DateTimeOffset end, int? limit, string? pageToken)
    {
        var symbolsParam = string.Join(",", symbols);
        var startStr = FormatUtcInstant(start);
        var endStr = FormatUtcInstant(end);

        // Always the multi-symbol route: it keys its results by symbol, while the single-symbol
        // route returns a bare array that the keyed response model cannot read.
        var url = $"{BaseUrl}/trades?symbols={Uri.EscapeDataString(symbolsParam)}&start={startStr}&end={endStr}&feed={Uri.EscapeDataString(_feed)}";

        if (limit is > 0)
            url += $"&limit={Math.Min(limit.Value, MaxPageSize)}";

        if (!string.IsNullOrEmpty(pageToken))
            url += $"&page_token={Uri.EscapeDataString(pageToken)}";

        return url;
    }



    /// <summary>
    /// Fetch historical auction data for a single symbol.
    /// </summary>
    public async Task<HistoricalAuctionsResult> GetHistoricalAuctionsAsync(
        string symbol,
        DateOnly start,
        DateOnly end,
        CancellationToken ct = default)
    {
        return await GetHistoricalAuctionsAsync(new[] { symbol }, start, end, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Fetch historical auction data for multiple symbols.
    /// </summary>
    public async Task<HistoricalAuctionsResult> GetHistoricalAuctionsAsync(
        IEnumerable<string> symbols,
        DateOnly start,
        DateOnly end,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ValidateCredentials();

        var symbolList = symbols.Select(NormalizeSymbol).ToList();
        ValidateSymbols(symbolList);

        var allAuctions = new List<HistoricalAuction>();
        string? nextPageToken = null;
        var pagination = new PaginationCursorGuard("Alpaca");

        do
        {
            pagination.Visit(nextPageToken);

            var url = BuildAuctionsUrl(symbolList, start, end, nextPageToken);
            Log.Information("Requesting Alpaca auctions for {Symbols} ({Url})", string.Join(",", symbolList), url);

            try
            {
                using var response = await ExecuteGetAsync(url, symbolList.First(), "auctions", ct).ConfigureAwait(false);
                await HandleHttpResponseOrThrowAsync(response, symbolList.First(), "auctions", ct).ConfigureAwait(false);

                var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var data = DeserializeResponse<AlpacaAuctionsResponse>(json, symbolList.First());

                if (data?.Auctions is null || data.Auctions.Count == 0)
                    break;

                foreach (var kvp in data.Auctions)
                {
                    var sym = kvp.Key;
                    foreach (var auctionDay in kvp.Value)
                    {
                        // A calendar date, not an instant: reading it as a timestamp would shift
                        // the session by a day on hosts east of UTC.
                        if (!DateOnly.TryParseExact(auctionDay.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                                DateTimeStyles.None, out var sessionDate))
                            continue;

                        // Skip if outside requested range
                        if (sessionDate < start || sessionDate > end)
                            continue;

                        var openingAuctions = (auctionDay.OpeningAuctions ?? Array.Empty<AlpacaAuctionPrice>())
                            .Where(a => a.Timestamp.HasValue && a.Price > 0)
                            .Select(a => new AuctionPrice(
                                Timestamp: a.Timestamp!.Value,
                                Price: a.Price,
                                Size: a.Size,
                                Exchange: a.Exchange,
                                Condition: a.Condition
                            ))
                            .ToList();

                        var closingAuctions = (auctionDay.ClosingAuctions ?? Array.Empty<AlpacaAuctionPrice>())
                            .Where(a => a.Timestamp.HasValue && a.Price > 0)
                            .Select(a => new AuctionPrice(
                                Timestamp: a.Timestamp!.Value,
                                Price: a.Price,
                                Size: a.Size,
                                Exchange: a.Exchange,
                                Condition: a.Condition
                            ))
                            .ToList();

                        allAuctions.Add(new HistoricalAuction(
                            Symbol: sym.ToUpperInvariant(),
                            SessionDate: sessionDate,
                            OpeningAuctions: openingAuctions,
                            ClosingAuctions: closingAuctions,
                            Source: Name,
                            SequenceNumber: sessionDate.DayNumber
                        ));
                    }
                }

                nextPageToken = data.NextPageToken;
            }
            catch (JsonException ex)
            {
                Log.Error(ex, "Failed to parse Alpaca auctions response for {Symbols}", string.Join(",", symbolList));
                throw new InvalidOperationException($"Failed to parse Alpaca auctions data", ex);
            }

        } while (!string.IsNullOrEmpty(nextPageToken));

        Log.Information("Fetched {Count} auction days for {Symbols} from Alpaca", allAuctions.Count, string.Join(",", symbolList));
        return new HistoricalAuctionsResult(allAuctions.OrderBy(a => a.SessionDate).ToList(), null, allAuctions.Count);
    }

    private string BuildAuctionsUrl(IReadOnlyList<string> symbols, DateOnly start, DateOnly end, string? pageToken)
    {
        var symbolsParam = string.Join(",", symbols);
        var startStr = start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        // A date-only end already covers that whole session. Asking for the day after reaches
        // into today when the range ends yesterday, which plans without recent SIP data refuse.
        var endStr = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // Always the multi-symbol route, whose results are keyed by symbol. No feed is sent:
        // auctions exist only on SIP, and Alpaca rejects the request when any other feed is named.
        var url = $"{BaseUrl}/auctions?symbols={Uri.EscapeDataString(symbolsParam)}&start={startStr}&end={endStr}";

        if (!string.IsNullOrEmpty(pageToken))
            url += $"&page_token={Uri.EscapeDataString(pageToken)}";

        return url;
    }



    private static bool ReachedLimit(int count, int? limit) => limit is > 0 && count >= limit.Value;

    private static int? RemainingLimit(int count, int? limit) => limit is > 0 ? Math.Max(limit.Value - count, 1) : null;

    // The trailing Z is a literal, so the instant must be converted to UTC first: formatting a
    // value that carries another offset would send its local clock time labelled as UTC.
    private static string FormatUtcInstant(DateTimeOffset instant) =>
        instant.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private void ValidateCredentials()
    {
        if (string.IsNullOrEmpty(_keyId) || string.IsNullOrEmpty(_secretKey))
            throw new InvalidOperationException("Alpaca API credentials are required. Set ALPACA_KEY_ID and ALPACA_SECRET_KEY environment variables or provide them in configuration.");
    }

    private string BuildUrl(string symbol, DateOnly? from, DateOnly? to, string? pageToken, string? adjustment = null)
    {
        var startDate = from?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "2000-01-01";
        var endDate = to?.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            ?? DateTime.UtcNow.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var url = $"{BaseUrl}/{symbol}/bars?timeframe=1Day&start={startDate}&end={endDate}&limit=10000&feed={Uri.EscapeDataString(_feed)}&adjustment={Uri.EscapeDataString(adjustment ?? _adjustment)}";

        if (!string.IsNullOrEmpty(pageToken))
        {
            url += $"&page_token={Uri.EscapeDataString(pageToken)}";
        }

        return url;
    }

    /// <summary>
    /// Alpaca uses standard ticker symbols in uppercase.
    /// </summary>
    protected override string NormalizeSymbol(string symbol)
    {
        return symbol.ToUpperInvariant().Trim();
    }



    private sealed class AlpacaBarsResponse
    {
        [JsonPropertyName("bars")]
        public List<AlpacaBar>? Bars { get; set; }

        [JsonPropertyName("symbol")]
        public string? Symbol { get; set; }

        [JsonPropertyName("next_page_token")]
        public string? NextPageToken { get; set; }
    }

    private sealed class AlpacaBar
    {
        [JsonPropertyName("t")]
        public DateTimeOffset? Timestamp { get; set; }

        [JsonPropertyName("o")]
        public decimal Open { get; set; }

        [JsonPropertyName("h")]
        public decimal High { get; set; }

        [JsonPropertyName("l")]
        public decimal Low { get; set; }

        [JsonPropertyName("c")]
        public decimal Close { get; set; }

        [JsonPropertyName("v")]
        public long Volume { get; set; }

        [JsonPropertyName("n")]
        public int TradeCount { get; set; }

        [JsonPropertyName("vw")]
        public decimal VolumeWeightedAvgPrice { get; set; }
    }

    // Historical Quotes Response Models
    private sealed class AlpacaQuotesResponse
    {
        [JsonPropertyName("quotes")]
        public Dictionary<string, List<AlpacaQuote>>? Quotes { get; set; }

        [JsonPropertyName("next_page_token")]
        public string? NextPageToken { get; set; }
    }

    private sealed class AlpacaQuote
    {
        [JsonPropertyName("t")]
        public DateTimeOffset? Timestamp { get; set; }

        [JsonPropertyName("ax")]
        public string? AskExchange { get; set; }

        [JsonPropertyName("ap")]
        public decimal AskPrice { get; set; }

        [JsonPropertyName("as")]
        public long AskSize { get; set; }

        [JsonPropertyName("bx")]
        public string? BidExchange { get; set; }

        [JsonPropertyName("bp")]
        public decimal BidPrice { get; set; }

        [JsonPropertyName("bs")]
        public long BidSize { get; set; }

        [JsonPropertyName("c")]
        public List<string>? Conditions { get; set; }

        [JsonPropertyName("z")]
        public string? Tape { get; set; }
    }

    // Historical Trades Response Models
    private sealed class AlpacaTradesResponse
    {
        [JsonPropertyName("trades")]
        public Dictionary<string, List<AlpacaTrade>>? Trades { get; set; }

        [JsonPropertyName("next_page_token")]
        public string? NextPageToken { get; set; }
    }

    private sealed class AlpacaTrade
    {
        [JsonPropertyName("t")]
        public DateTimeOffset? Timestamp { get; set; }

        [JsonPropertyName("x")]
        public string? Exchange { get; set; }

        [JsonPropertyName("p")]
        public decimal Price { get; set; }

        [JsonPropertyName("s")]
        public long Size { get; set; }

        [JsonPropertyName("c")]
        public List<string>? Conditions { get; set; }

        // A number for equities; kept as an element so either a number or a string is accepted.
        [JsonPropertyName("i")]
        public JsonElement TradeId { get; set; }

        [JsonPropertyName("z")]
        public string? Tape { get; set; }
    }

    // Historical Auctions Response Models
    private sealed class AlpacaAuctionsResponse
    {
        [JsonPropertyName("auctions")]
        public Dictionary<string, List<AlpacaAuctionDay>>? Auctions { get; set; }

        [JsonPropertyName("next_page_token")]
        public string? NextPageToken { get; set; }
    }

    private sealed class AlpacaAuctionDay
    {
        [JsonPropertyName("d")]
        public string? Date { get; set; }

        [JsonPropertyName("o")]
        public AlpacaAuctionPrice[]? OpeningAuctions { get; set; }

        [JsonPropertyName("c")]
        public AlpacaAuctionPrice[]? ClosingAuctions { get; set; }
    }

    private sealed class AlpacaAuctionPrice
    {
        [JsonPropertyName("t")]
        public DateTimeOffset? Timestamp { get; set; }

        [JsonPropertyName("p")]
        public decimal Price { get; set; }

        [JsonPropertyName("s")]
        public long Size { get; set; }

        [JsonPropertyName("x")]
        public string? Exchange { get; set; }

        [JsonPropertyName("c")]
        public string? Condition { get; set; }
    }

}
