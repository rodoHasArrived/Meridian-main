using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Core.Exceptions;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.DataSources;
using Meridian.Infrastructure.Http;
using Meridian.Infrastructure.Utilities;
using Serilog;

namespace Meridian.Infrastructure.Adapters.Tiingo;

/// <summary>
/// Historical data provider using Tiingo API (free tier with API key).
/// Provides excellent dividend-adjusted OHLCV data with full adjustment history.
/// Coverage: 65,000+ US/international equities, ETFs, mutual funds.
/// Free tier: 1,000 requests/day, 50 requests/hour.
/// Extends BaseHistoricalDataProvider for common functionality.
/// </summary>
[DataSource("tiingo", "Tiingo (free tier)", DataSourceType.Historical, DataSourceCategory.Free,
    Priority = 15, Description = "Dividend-adjusted historical OHLCV data via Tiingo API")]
[ImplementsAdr("ADR-001", "Tiingo historical data provider implementation")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
[ImplementsAdr("ADR-005", "Attribute-based provider discovery")]
[RequiresCredential("TIINGO_API_TOKEN",
    EnvironmentVariables = new[] { "TIINGO_API_TOKEN", "TIINGO__TOKEN" },
    DisplayName = "API Token",
    Description = "Tiingo API token from https://www.tiingo.com/account/api/token")]
public sealed class TiingoHistoricalDataProvider : BaseHistoricalDataProvider
{
    private const string BaseUrl = "https://api.tiingo.com/tiingo/daily";

    private readonly string? _apiToken;


    public override string Name => "tiingo";
    public override string DisplayName => "Tiingo (free tier)";
    public override string Description => "High-quality dividend-adjusted OHLCV for US/international equities with corporate actions.";
    protected override string HttpClientName => HttpClientNames.TiingoHistorical;



    public override int Priority => RuntimeOptions?.Priority ?? Meridian.Core.Config.BackfillProviderCatalog.TiingoPriority;
    public override TimeSpan RateLimitDelay => RuntimeOptions?.Requests is { } requests
        ? TimeSpan.FromTicks((RuntimeOptions.Window ?? RateLimitWindow).Ticks / requests)
        : TimeSpan.FromSeconds(1.5); // 50 requests/hour = ~72 seconds between requests
    public override int MaxRequestsPerWindow => RuntimeOptions?.Requests ?? Meridian.Core.Config.BackfillProviderCatalog.TiingoPerHour;
    public override TimeSpan RateLimitWindow => RuntimeOptions?.Window ?? TimeSpan.FromHours(1);

    /// <summary>
    /// Tiingo supports adjusted bars with corporate actions for multiple markets.
    /// </summary>
    public override HistoricalDataCapabilities Capabilities { get; } =
        HistoricalDataCapabilities.BarsOnly.WithMarkets("US", "UK", "DE", "CA", "AU");


    public TiingoHistoricalDataProvider(string? apiToken = null, HttpClient? httpClient = null, ILogger? log = null, BackfillProviderRuntimeOptions? runtimeOptions = null)
        : base(httpClient, log, runtimeOptions: runtimeOptions)
    {
        _apiToken = apiToken ?? Environment.GetEnvironmentVariable("TIINGO_API_TOKEN");

        // Content-Type is a content header, not a request header - it's set per-request on the Content object
        // No need to set it globally since each request will set it on its StringContent

        if (!string.IsNullOrEmpty(_apiToken))
        {
            Http.DefaultRequestHeaders.Add("Authorization", $"Token {_apiToken}");
        }
    }

    /// <summary>
    /// Tiingo uses uppercase tickers with dots replaced by dashes.
    /// </summary>
    protected override string NormalizeSymbol(string symbol)
    {
        return SymbolNormalization.NormalizeForTiingo(symbol);
    }

    public override async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(_apiToken))
        {
            Log.Warning("Tiingo API token not configured. Set TIINGO_API_TOKEN environment variable or configure in settings.");
            return false;
        }

        try
        {
            // Quick health check with metadata endpoint
            var url = $"{BaseUrl}/AAPL?token={_apiToken}";
            using var response = await ExecuteGetAsync(url, "AAPL", "availability", ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A cancelled probe says nothing about availability; let the caller stop.
            throw;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Daily bars prefer the adjusted set (fully adjusted); rows without it fall back to raw prices and are refused by consumers that require fully adjusted bars.</summary>
    public override HistoricalPriceBasis DeclaredDailyPriceBasis => HistoricalPriceBasis.FullyAdjusted;

    public override async Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(
        string symbol,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct = default)
    {
        var adjustedBars = await GetAdjustedDailyBarsAsync(symbol, from, to, ct).ConfigureAwait(false);
        return adjustedBars.Select(b => b.ToHistoricalBar(preferAdjusted: true)).ToList();
    }

    public override async Task<IReadOnlyList<AdjustedHistoricalBar>> GetAdjustedDailyBarsAsync(
        string symbol,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ValidateSymbol(symbol);

        if (string.IsNullOrEmpty(_apiToken))
            throw new InvalidOperationException("Tiingo API token is required. Set TIINGO_API_TOKEN environment variable.");

        var normalizedSymbol = NormalizeSymbol(symbol);

        // Build URL with date range
        var startDate = from?.ToString("yyyy-MM-dd") ?? "2000-01-01";
        var endDate = to?.ToString("yyyy-MM-dd") ?? DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd");

        var url = $"{BaseUrl}/{normalizedSymbol}/prices?startDate={startDate}&endDate={endDate}&token={_apiToken}";

        Log.Information("Requesting Tiingo history for {Symbol} ({StartDate} to {EndDate})", symbol, startDate, endDate);

        try
        {
            using var response = await ExecuteGetAsync(url, symbol, "history", ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadRedactedErrorAsync(ct).ConfigureAwait(false);
                Log.Warning("Tiingo returned {Status} for {Symbol}: {Error}",
                    response.StatusCode, symbol, error);

                if ((int)response.StatusCode == 429)
                {
                    var retryAfter = HttpResponseHandler.ExtractRetryAfter(response) ?? TimeSpan.FromMinutes(1);
                    throw CreateRateLimitException(
                        $"Tiingo rate limit exceeded (429) for {symbol}",
                        symbol,
                        retryAfter,
                        response);
                }

                throw new InvalidOperationException($"Tiingo returned {(int)response.StatusCode} for symbol {symbol}");
            }

            // A partial body cannot prove which sessions the requested range contains.
            if (CorporateActionFetchResult.IsPartialResponse(response))
                throw InvalidResponse(symbol, "incomplete HTTP response");

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var prices = DeserializeResponse<List<TiingoPriceData>>(json, symbol);

            if (prices is null || prices.Count == 0)
            {
                Log.Warning("No data returned from Tiingo for {Symbol}", symbol);
                return Array.Empty<AdjustedHistoricalBar>();
            }

            // Admit the whole response before filtering so a conflicting duplicate outside the
            // requested range still rejects it: the vendor contradicted itself in this payload.
            var admitted = new Dictionary<DateOnly, TiingoPriceData>();
            foreach (var price in prices)
            {
                ct.ThrowIfCancellationRequested();
                if (price is null)
                    throw InvalidResponse(symbol, "null price record");
                if (!TiingoSessionDate.TryParse(price.Date, out var parsedDate))
                    throw InvalidResponse(symbol, "missing or malformed session date");
                if (price.Volume is null)
                    throw InvalidResponse(symbol, $"missing volume for session {parsedDate:yyyy-MM-dd}");

                if (admitted.TryGetValue(parsedDate, out var existing))
                {
                    if (!existing.HasSameObservation(price))
                        throw InvalidResponse(symbol, $"conflicting observations for session {parsedDate:yyyy-MM-dd}");
                    continue;
                }

                admitted[parsedDate] = price;
            }

            var bars = new List<AdjustedHistoricalBar>();

            foreach (var (sessionDate, price) in admitted)
            {
                // Skip if outside requested range
                if (from.HasValue && sessionDate < from.Value)
                    continue;
                if (to.HasValue && sessionDate > to.Value)
                    continue;

                // Only Tiingo's declared splitFactor is split evidence. The adjClose/close ratio
                // also moves on dividends, so it is never used to infer a split.
                var split = ProviderCorporateActionObservation.ClassifySplitFactor(price.SplitFactor);
                if (split.State == CorporateActionObservationState.Invalid)
                    throw InvalidResponse(symbol, $"invalid split factor for session {sessionDate:yyyy-MM-dd}");

                var dividend = ProviderCorporateActionObservation.ClassifyCashDividend(price.DivCash);
                if (dividend.State == CorporateActionObservationState.Invalid)
                    throw InvalidResponse(symbol, $"invalid dividend cash for session {sessionDate:yyyy-MM-dd}");

                // Validate OHLC using base class helper
                if (!ValidateOhlc(price.Open, price.High, price.Low, price.Close, symbol, sessionDate))
                    continue;

                bars.Add(new AdjustedHistoricalBar(
                    Symbol: symbol.ToUpperInvariant(),
                    SessionDate: sessionDate,
                    Open: price.Open,
                    High: price.High,
                    Low: price.Low,
                    Close: price.Close,
                    Volume: (long)price.Volume!.Value,
                    Source: Name,
                    SequenceNumber: sessionDate.DayNumber,
                    AdjustedOpen: price.AdjOpen,
                    AdjustedHigh: price.AdjHigh,
                    AdjustedLow: price.AdjLow,
                    AdjustedClose: price.AdjClose,
                    AdjustedVolume: price.AdjVolume.HasValue ? (long)price.AdjVolume.Value : null,
                    SplitFactor: split.Value,
                    DividendAmount: dividend.Value,
                    PriceBasis: HistoricalPriceBasis.Raw,
                    AdjustedPriceBasis: HistoricalPriceBasis.FullyAdjusted
                )
                {
                    ExactVolume = FractionalVolume(price.Volume),
                    ExactAdjustedVolume = FractionalVolume(price.AdjVolume)
                });
            }

            Log.Information("Fetched {Count} bars for {Symbol} from Tiingo", bars.Count, symbol);
            return bars.OrderBy(b => b.SessionDate).ToList();
        }
        catch (JsonException ex)
        {
            Log.Error(ex, "Failed to parse Tiingo response for {Symbol}", symbol);
            throw new InvalidOperationException($"Failed to parse Tiingo data for {symbol}", ex);
        }
    }


    // Tiingo divides volume by the split factor, so an adjusted volume need not be whole. Only a
    // value the whole-share field cannot hold is carried, so other bars stay byte for byte the same.
    private static decimal? FractionalVolume(decimal? volume)
        => volume is { } value && value != decimal.Truncate(value) ? value : null;

    private DataProviderException InvalidResponse(string symbol, string reason)
        => new($"Tiingo historical response rejected: {reason}.", provider: Name, symbol: symbol);

    private sealed class TiingoPriceData
    {
        public bool HasSameObservation(TiingoPriceData other)
            => Open == other.Open && High == other.High && Low == other.Low && Close == other.Close
               && Volume == other.Volume && AdjOpen == other.AdjOpen && AdjHigh == other.AdjHigh
               && AdjLow == other.AdjLow && AdjClose == other.AdjClose && AdjVolume == other.AdjVolume
               && DivCash == other.DivCash && SplitFactor == other.SplitFactor;

        [JsonPropertyName("date")]
        public string? Date { get; set; }

        [JsonPropertyName("open")]
        public decimal Open { get; set; }

        [JsonPropertyName("high")]
        public decimal High { get; set; }

        [JsonPropertyName("low")]
        public decimal Low { get; set; }

        [JsonPropertyName("close")]
        public decimal Close { get; set; }

        [JsonPropertyName("volume")]
        public decimal? Volume { get; set; }

        [JsonPropertyName("adjOpen")]
        public decimal? AdjOpen { get; set; }

        [JsonPropertyName("adjHigh")]
        public decimal? AdjHigh { get; set; }

        [JsonPropertyName("adjLow")]
        public decimal? AdjLow { get; set; }

        [JsonPropertyName("adjClose")]
        public decimal? AdjClose { get; set; }

        [JsonPropertyName("adjVolume")]
        public decimal? AdjVolume { get; set; }

        [JsonPropertyName("divCash")]
        public decimal? DivCash { get; set; }

        [JsonPropertyName("splitFactor")]
        public decimal? SplitFactor { get; set; }
    }

}
