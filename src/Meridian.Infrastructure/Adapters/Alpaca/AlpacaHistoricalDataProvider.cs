using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Meridian.Contracts.Domain.Models;
using AlpacaBackfillConfig = Meridian.Core.Config.AlpacaBackfillConfig;
using Meridian.Core.Exceptions;
using Meridian.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.DataSources;
using Meridian.Infrastructure.Http;
using Meridian.ProviderSdk;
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
public sealed partial class AlpacaHistoricalDataProvider : BaseHistoricalDataProvider, IHistoricalAcquisitionEvidenceProvider
{
    private const string BaseUrl = "https://data.alpaca.markets/v2/stocks";
    // Largest page Alpaca serves for quotes and trades.
    private const int MaxPageSize = 10000;
    private const string EnvKeyId = "ALPACA_KEY_ID";
    private const string EnvSecretKey = "ALPACA_SECRET_KEY";
    private static readonly TimeSpan SipDelay = TimeSpan.FromMinutes(15);

    private readonly string? _keyId;
    private readonly string? _secretKey;
    private readonly string _feed;
    private readonly TimeProvider _observationClock;
    private readonly string _adjustment;
    private readonly int _priority;
    private readonly int _maxRequestsPerWindow = 200; // default; overridden by constructor parameter


    public override string Name => "alpaca";

    // Only an admitted response establishes access. An HTTP 200 error envelope,
    // a missing page or a rejected row must not clear an earlier refusal.
    protected override bool RefusesInResponseBody => true;

    /// <summary>Bars differ by feed (IEX vs SIP) and by adjustment, so both identify the dataset.</summary>
    public override string CoverageFeed => $"{_feed}:{_adjustment}";
    public override string DisplayName => "Alpaca Markets";
    public override string Description => "Daily and intraday OHLCV bars with split/dividend adjustments for US equities.";
    protected override string HttpClientName => HttpClientNames.AlpacaHistorical;



    public override int Priority => RuntimeOptions?.Priority ?? _priority;
    public override TimeSpan RateLimitDelay => TimeSpan.FromMinutes(1) / (RuntimeOptions?.Requests ?? _maxRequestsPerWindow);
    public override int MaxRequestsPerWindow => RuntimeOptions?.Requests ?? _maxRequestsPerWindow;
    /// <summary>The configured historical feed, independent of streaming entitlements.</summary>
    public string HistoricalFeed => _feed;
    internal string HistoricalAdjustment => _adjustment;
    public override TimeSpan RateLimitWindow => TimeSpan.FromMinutes(1);

    /// <summary>
    /// The independent auction endpoint has no feed parameter. A latest-only feed
    /// cannot establish access to historical bars, trades or quotes.
    /// </summary>
    public override HistoricalDataCapabilities Capabilities { get; }


    /// <summary>
    /// Creates a new Alpaca historical data provider.
    /// </summary>
    /// <param name="keyId">API Key ID (falls back to ALPACA_KEY_ID env var).</param>
    /// <param name="secretKey">API Secret Key (falls back to ALPACA_SECRET_KEY env var).</param>
    /// <param name="feed">Range reads accept iex, sip, boats and otc. Other known stream
    /// names can be loaded from shared settings but cannot authorize a historical range.</param>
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
        : this(keyId, secretKey, feed, adjustment, priority, rateLimitPerMinute, httpClient, log, TimeProvider.System)
    {
    }

    internal AlpacaHistoricalDataProvider(string? keyId, string? secretKey, string feed, string adjustment,
        int priority, int rateLimitPerMinute, HttpClient? httpClient, ILogger? log, TimeProvider clock)
        : base(httpClient, log, timeProvider: clock,
            runtimeOptions: new BackfillProviderRuntimeOptions(priority, rateLimitPerMinute, TimeSpan.FromMinutes(1)))
    {
        _keyId = keyId ?? Environment.GetEnvironmentVariable(EnvKeyId);
        _secretKey = secretKey ?? Environment.GetEnvironmentVariable(EnvSecretKey);
        _observationClock = clock;
        _feed = ValidateFeed(feed);
        Capabilities = AlpacaBackfillConfig.SupportsRange(_feed)
            ? HistoricalDataCapabilities.FullFeatured
            : HistoricalDataCapabilities.None with { Auctions = true };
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

    internal HistoricalPriceBasis RequestedPriceBasis => _adjustment switch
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

    private void RequireRangeFeed()
    {
        if (!AlpacaBackfillConfig.SupportsRange(_feed))
            throw new ConfigurationException(
                $"Alpaca feed '{_feed}' does not support v2 historical bars, trades or quotes. Configure iex, sip, boats or otc for backfill.",
                configPath: "Backfill:Providers:Alpaca:Feed");
    }

    public override async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!AlpacaBackfillConfig.SupportsRange(_feed))
        {
            Log.Warning("Alpaca feed {Feed} is unavailable for v2 historical ranges", _feed);
            return false;
        }
        if (string.IsNullOrEmpty(_keyId) || string.IsNullOrEmpty(_secretKey))
        {
            Log.Warning("Alpaca API credentials not configured");
            return false;
        }

        try
        {
            // Quick health check with a known symbol
            var url = $"{BaseUrl}/AAPL/bars?timeframe=1Day&start=2024-01-02&end=2024-01-03&limit=1&feed={_feed}";
            using var response = await ExecuteGetAsync(url, "AAPL", "availability", ct,
                maxResponseBytes: 1024 * 1024).ConfigureAwait(false);
            if (response.StatusCode != System.Net.HttpStatusCode.OK)
                return false;

            using var document = await ReadAdmittedPageAsync(response, DailyBarsDataset, "AAPL", firstPage: true, ct)
                .ConfigureAwait(false);
            if (document is null)
                return false;
            var (bars, _) = AdmitBarsEnvelope(document.RootElement, "AAPL", DailyBarsDataset);
            if (bars is { } records)
            {
                foreach (var row in records.EnumerateArray())
                    AdmitDailyBar(row, "AAPL", new(2024, 1, 2), new(2024, 1, 3), DailyBarsDataset);
            }
            return true;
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
        => (await AcquireDailyBarsAsync(symbol, from, to, ct).ConfigureAwait(false)).Bars;

    /// <inheritdoc />
    public async Task<HistoricalDailyBarAcquisition> AcquireDailyBarsAsync(
        string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
    {
        var (source, received) = await ReadDailyAsync(symbol, from, to, ct).ConfigureAwait(false);
        var bars = source.Select(static b => b.ToHistoricalBar(preferAdjusted: true)).ToArray();
        var evidence = HistoricalAcquisitionEvidence.WithOpenDays(
            HistoricalAcquisitionAttestation.Unattested(Name, bars.Length),
            bars.Where(static b => b.AggregateWindow is { IsPartial: true }).Select(static b => b.SessionDate));
        if (evidence.Completeness == HistoricalAcquisitionCompleteness.Partial)
            evidence = evidence with { RowsReceived = received, DuplicateRowsCollapsed = received - bars.Length };
        return new(bars, evidence);
    }

    /// <summary>
    /// Fetches daily bars. Every page must name the requested instrument and carry the required
    /// bar and continuation fields; a malformed bar, a session outside the window, two different
    /// bars for one session or an unfinishable page chain fails the whole retrieval with an
    /// <see cref="AlpacaHistoricalAdmissionException"/> instead of returning the pages that did load.
    /// </summary>
    public override async Task<IReadOnlyList<AdjustedHistoricalBar>> GetAdjustedDailyBarsAsync(string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
        => (await ReadDailyAsync(symbol, from, to, ct).ConfigureAwait(false)).Bars;

    private async Task<(IReadOnlyList<AdjustedHistoricalBar> Bars, int RowsReceived)> ReadDailyAsync(
        string symbol, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ValidateSymbol(symbol);
        ValidateCredentials();
        RequireRangeFeed();

        if (from > to)
            throw new ArgumentException("Daily bar dates require an ordered session window.", nameof(to));

        var normalizedSymbol = NormalizeSymbol(symbol);
        var sessions = new Dictionary<DateOnly, AdmittedBar>();
        var window = new DailyRequestWindow();
        var rowsReceived = 0;
        var end = DailyEnd(to);
        (string Request, DateTimeOffset At)? answer = null;
        string? nextPageToken = null;
        var pagination = new PaginationCursorGuard("Alpaca");
        var pages = 0;

        do
        {
            ct.ThrowIfCancellationRequested();
            pagination.Visit(nextPageToken);
            if (++pages > MaxDailyBarPages)
            {
                throw Reject(AlpacaHistoricalRejection.IncompletePagination, DailyBarsDataset, normalizedSymbol,
                    $"pagination exceeded {MaxDailyBarPages} pages");
            }

            var url = BuildUrl(normalizedSymbol, from, to, nextPageToken);
            Log.Information("Requesting Alpaca history for {Symbol} ({Url})", SanitizeLogText(normalizedSymbol), SanitizeLogText(url));

            var page = await ExecuteObservedGetAsync(url, normalizedSymbol, "history", ct,
                classify: (sent, received) =>
                {
                    // Without an explicit end Alpaca can cap the response at 15 minutes
                    // ago. A successful answer alone does not establish real-time SIP.
                    window.ObservePage(_feed == "sip" && end is null ? sent - SipDelay : sent);
                    return AccessRequest(DailyBarsDataset, end, sent, received);
                }).ConfigureAwait(false);
            using var response = page.Response;
            await HandleHttpResponseOrThrowAsync(response, normalizedSymbol, "bars", ct).ConfigureAwait(false);
            using var document = await ReadAdmittedPageAsync(response, DailyBarsDataset, normalizedSymbol, firstPage: pages == 1, ct)
                .ConfigureAwait(false);
            if (document is null)
                break; // A first-page 404 says nothing about this feed's permissions.

            var (bars, token) = AdmitBarsEnvelope(document.RootElement, normalizedSymbol, DailyBarsDataset);
            answer = (page.Request, page.ReceivedAt);
            nextPageToken = token;
            if (bars is not { } records)
                continue;

            foreach (var record in records.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                var bar = AdmitDailyBar(record, normalizedSymbol, from, to, DailyBarsDataset);
                rowsReceived++;
                if (sessions.TryGetValue(bar.SessionDate, out var existing) && existing != bar)
                {
                    throw Reject(AlpacaHistoricalRejection.ConflictingObservation, DailyBarsDataset, normalizedSymbol,
                        $"two different bars were returned for {bar.SessionDate:yyyy-MM-dd}");
                }

                sessions[bar.SessionDate] = bar;
            }
        } while (!string.IsNullOrEmpty(nextPageToken));

        ct.ThrowIfCancellationRequested();
        if (sessions.Count == 0)
            Log.Warning("No data returned from Alpaca for {Symbol}", SanitizeLogText(normalizedSymbol));

        // Alpaca returns adjusted prices when an adjustment is requested.
        var isAdjusted = _adjustment != "raw";
        var allBars = sessions.Values.OrderBy(static bar => bar.SessionDate).Select(bar => new AdjustedHistoricalBar(
            Symbol: normalizedSymbol,
            SessionDate: bar.SessionDate,
            Open: bar.Open,
            High: bar.High,
            Low: bar.Low,
            Close: bar.Close,
            Volume: bar.Volume,
            Source: Name,
            SequenceNumber: bar.SessionDate.DayNumber,
            AdjustedOpen: isAdjusted ? bar.Open : null,
            AdjustedHigh: isAdjusted ? bar.High : null,
            AdjustedLow: isAdjusted ? bar.Low : null,
            AdjustedClose: isAdjusted ? bar.Close : null,
            AdjustedVolume: isAdjusted ? bar.Volume : null,
            SplitFactor: null,
            DividendAmount: null,
            PriceBasis: RequestedPriceBasis,
            AdjustedPriceBasis: isAdjusted ? RequestedPriceBasis : HistoricalPriceBasis.Unknown
        )
        {
            // A nominal interval. The response does not declare which
            // sessions contribute to each measurement.
            AggregateWindow = new(bar.StartUtc, "1Day", TimeSpan.FromDays(1), "daily", false)
            {
                Feed = _feed,
                TradeCount = bar.TradeCount,
                Vwap = bar.Vwap,
                IsPartial = window.IsOpen(bar.SessionDate)
            }
        }).ToList();

        Log.Information("Fetched {Count} bars for {Symbol} from Alpaca", allBars.Count, SanitizeLogText(normalizedSymbol));
        if (answer is { } last)
            RecordHistoricalAccess(last.Request, refusal: null, last.At);
        return (allBars, rowsReceived);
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
    /// Fetch historical NBBO quotes for multiple symbols. Quotes are admitted only with every
    /// price and size present (zero is kept as an empty book side), and only for requested
    /// instruments. <see cref="HistoricalQuotesResult.Coverage"/> says which instruments were
    /// examined completely.
    /// </summary>
    public async Task<HistoricalQuotesResult> GetHistoricalQuotesAsync(
        IEnumerable<string> symbols,
        DateTimeOffset start,
        DateTimeOffset end,
        int? limit = null,
        CancellationToken ct = default)
    {
        var (quotes, nextPageToken, symbolList) = await FetchKeyedObservationsAsync(
            symbols, QuotesDataset, start, end, limit,
            (row, symbol, sequence) => AdmitQuote(row, symbol, sequence, start, end), ct).ConfigureAwait(false);

        var ordered = quotes.OrderBy(q => q.Timestamp).ThenBy(q => q.NanosecondRemainder).ToList();
        var trimmed = limit is > 0 && ordered.Count > limit.Value;
        if (trimmed)
            ordered.RemoveRange(limit!.Value, ordered.Count - limit.Value);
        // A remaining page token tells the caller the window holds more than was returned.
        var coverage = DescribeCoverage(symbolList, ordered.Select(static q => q.Symbol),
            truncated: trimmed || !string.IsNullOrEmpty(nextPageToken));
        return new HistoricalQuotesResult(ordered, nextPageToken, ordered.Count, coverage);
    }

    private string BuildTicksUrl(string route, IReadOnlyList<string> symbols, DateTimeOffset start, DateTimeOffset end, int? limit, string? pageToken)
    {
        var symbolsParam = string.Join(",", symbols);
        var startStr = FormatUtcInstant(start);
        var endStr = FormatUtcInstant(end);

        // Always the multi-symbol route: it keys its results by symbol, while the single-symbol
        // route returns a bare array that the keyed response model cannot read.
        var url = $"{BaseUrl}/{route}?symbols={Uri.EscapeDataString(symbolsParam)}&start={startStr}&end={endStr}&feed={Uri.EscapeDataString(_feed)}";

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
    /// Fetch historical trades for multiple symbols. Trades are admitted only with a timestamp,
    /// a positive price and a positive size, and only for requested instruments. Official prices
    /// on the same route count against the row limit and are retained separately. A trade without
    /// Alpaca's own identifier is marked <see cref="HistoricalTradeIdSource.RetrievalLocal"/>.
    /// <see cref="HistoricalTradesResult.Coverage"/> says which instruments were examined completely.
    /// </summary>
    public async Task<HistoricalTradesResult> GetHistoricalTradesAsync(
        IEnumerable<string> symbols,
        DateTimeOffset start,
        DateTimeOffset end,
        int? limit = null,
        CancellationToken ct = default)
    {
        var (trades, nextPageToken, symbolList) = await FetchKeyedObservationsAsync(
            symbols, TradesDataset, start, end, limit,
            (row, symbol, sequence) => AdmitTrade(row, symbol, sequence, start, end), ct).ConfigureAwait(false);

        var ordered = trades.OrderBy(t => t.Timestamp).ThenBy(t => t.NanosecondRemainder).ToList();
        var trimmed = limit is > 0 && ordered.Count > limit.Value;
        if (trimmed)
            ordered.RemoveRange(limit!.Value, ordered.Count - limit.Value);
        // A remaining page token tells the caller the window holds more than was returned.
        var coverage = DescribeCoverage(symbolList, ordered.Select(static t => t.Symbol),
            truncated: trimmed || !string.IsNullOrEmpty(nextPageToken));
        return HistoricalTradeRow.Split(ordered, nextPageToken, coverage);
    }

    /// <summary>
    /// Pages through a multi-symbol trades or quotes route. A page with no observations is not
    /// the end of the window while it still carries a continuation token; only a null token ends
    /// the retrieval, unless the caller's limit is reached first.
    /// </summary>
    private async Task<(List<T> Observations, string? NextPageToken, IReadOnlyList<string> Symbols)> FetchKeyedObservationsAsync<T>(
        IEnumerable<string> symbols,
        string dataset,
        DateTimeOffset start,
        DateTimeOffset end,
        int? limit,
        Func<JsonElement, string, long, T> admit,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfLessThan(end, start);
        ValidateCredentials();
        RequireRangeFeed();
        ArgumentNullException.ThrowIfNull(symbols);

        var symbolList = symbols.Select(NormalizeSymbol).ToList();
        ValidateSymbols(symbolList);
        var scope = string.Join(",", symbolList);

        var observations = new List<T>();
        (string Request, DateTimeOffset At) answer;
        string? nextPageToken = null;
        var pagination = new PaginationCursorGuard("Alpaca");
        long sequenceNumber = 0;
        var pages = 0;

        do
        {
            ct.ThrowIfCancellationRequested();
            pagination.Visit(nextPageToken);

            // Each page asks only for what the limit still allows, so nothing fetched is discarded
            // and the page token returned to the caller continues exactly where the result ends.
            var url = BuildTicksUrl(dataset, symbolList, start, end, RemainingLimit(observations.Count, limit), nextPageToken);
            Log.Information("Requesting Alpaca {Dataset} for {Symbols} ({Url})", dataset, SanitizeLogText(scope), SanitizeLogText(url));

            var page = await ExecuteObservedGetAsync(url, symbolList[0], dataset, ct,
                classify: (sent, received) => AccessRequest(dataset, end, sent, received)).ConfigureAwait(false);
            using var response = page.Response;
            answer = (page.Request, page.ReceivedAt);
            await HandleHttpResponseOrThrowAsync(response, symbolList[0], dataset, ct).ConfigureAwait(false);
            using var document = await ReadAdmittedPageAsync(response, dataset, scope, firstPage: ++pages == 1, ct)
                .ConfigureAwait(false) ?? throw Reject(AlpacaHistoricalRejection.PartialResponse, dataset, scope, "missing tick page");
            var (groups, token) = AdmitKeyedEnvelope(document.RootElement, dataset, symbolList, scope);
            nextPageToken = token;
            foreach (var (symbol, records) in groups)
            {
                foreach (var record in records.EnumerateArray())
                {
                    ct.ThrowIfCancellationRequested();
                    observations.Add(admit(record, symbol, sequenceNumber++));
                }
            }

            // The caller's limit bounds the result, not just the page size: without this a small
            // limit pages through the whole window a few records at a time.
        } while (!string.IsNullOrEmpty(nextPageToken) && !ReachedLimit(observations.Count, limit));

        ct.ThrowIfCancellationRequested();
        Log.Information("Fetched {Count} {Dataset} for {Symbols} from Alpaca", observations.Count, dataset, SanitizeLogText(scope));
        RecordHistoricalAccess(answer.Request, refusal: null, answer.At);
        return (observations, nextPageToken, symbolList);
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
            Log.Information("Requesting Alpaca auctions for {Symbols} ({Url})", SanitizeLogText(string.Join(",", symbolList)), SanitizeLogText(url));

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
                Log.Error(ex, "Failed to parse Alpaca auctions response for {Symbols}", SanitizeLogText(string.Join(",", symbolList)));
                throw new InvalidOperationException($"Failed to parse Alpaca auctions data", ex);
            }

        } while (!string.IsNullOrEmpty(nextPageToken));

        Log.Information("Fetched {Count} auction days for {Symbols} from Alpaca", allAuctions.Count, SanitizeLogText(string.Join(",", symbolList)));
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



    // Symbols and URLs come from callers; strip line breaks so they cannot forge extra lines in
    // the plain-text log file (same rule as BackfillCoordinator and HistoricalBackfillService).
    private static string SanitizeLogText(string? value) =>
        (value ?? string.Empty).Replace('\r', '_').Replace('\n', '_');

    private static bool ReachedLimit(int count, int? limit) => limit is > 0 && count >= limit.Value;

    private static int? RemainingLimit(int count, int? limit) => limit is > 0 ? Math.Max(limit.Value - count, 1) : null;

    // Dropping fractional seconds can turn a populated tick window into an empty one.
    // Optional digits keep whole-second requests unchanged.
    private static string FormatUtcInstant(DateTimeOffset instant) =>
        instant.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);

    private void ValidateCredentials()
    {
        if (string.IsNullOrEmpty(_keyId) || string.IsNullOrEmpty(_secretKey))
            throw new InvalidOperationException("Alpaca API credentials are required. Set ALPACA_KEY_ID and ALPACA_SECRET_KEY environment variables or provide them in configuration.");
    }

    private static readonly DateOnly DefaultFirstSession = new(2000, 1, 1);

    // Alpaca labels the day at New York midnight. A continuation may reflect
    // the first page's state even if the chain finishes after midnight.
    private sealed class DailyRequestWindow
    {
        private DateOnly? _firstPage;

        public void ObservePage(DateTimeOffset cutoff) => _firstPage ??= UsEquityTradeDate.CalendarDate(cutoff);

        public bool IsOpen(DateOnly session) => _firstPage is null || session >= _firstPage.Value;
    }

    // Keep a bounded vocabulary. Only validated feed names and adapter constants
    // reach the access report. The age of the requested end does not identify a
    // plan or authorize a stream. Keep in-flight boundary crossings separate.
    internal string AccessRequest(string dataset, DateTimeOffset? end, DateTimeOffset sent, DateTimeOffset received)
    {
        if (_feed != "sip")
            return $"{_feed.ToUpperInvariant()} {dataset}";

        var scope = end is null ? "provider cutoff"
            : (sent - end >= SipDelay) != (received - end >= SipDelay) ? "crossed the 15-minute boundary"
            : sent - end >= SipDelay ? "end at least 15 minutes before request"
            : "end within the last 15 minutes or later";
        return $"SIP ({scope}) {dataset}";
    }

    private static DateTimeOffset? DailyEnd(DateOnly? to) => to is { } last && last < DateOnly.MaxValue
        ? UsEquityTradeDate.CalendarStartUtc(last.AddDays(1)).AddTicks(-1) : null;

    private string BuildUrl(string symbol, DateOnly? from, DateOnly? to, string? pageToken, string? adjustment = null)
    {
        // Both limits are inclusive. Resolve each midnight independently for
        // DST and stop before the following bar. With no end, Alpaca applies
        // the requesting feed's own cutoff.
        var start = UsEquityTradeDate.CalendarStartUtc(from ?? DefaultFirstSession);
        var url = $"{BaseUrl}/{symbol}/bars?timeframe=1Day&start={FormatUtcInstant(start)}";
        if (DailyEnd(to) is { } end)
            url += $"&end={FormatUtcInstant(end)}";
        url += $"&limit=10000&feed={Uri.EscapeDataString(_feed)}&adjustment={Uri.EscapeDataString(adjustment ?? _adjustment)}";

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
