using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Exceptions;
using Meridian.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.DataSources;
using Meridian.Infrastructure.Http;
using Meridian.Infrastructure.Utilities;
using Serilog;

namespace Meridian.Infrastructure.Adapters.Finnhub;

/// <summary>
/// Historical data provider using Finnhub API (free tier with API key).
/// Generous free tier: 60 API calls/minute.
/// Coverage: 60,000+ global securities with company fundamentals.
/// Best for: Earnings data, fundamentals, news, and high-frequency backfill operations.
/// Extends BaseHistoricalDataProvider for common functionality including:
/// - HTTP resilience (retry, circuit breaker)
/// - Rate limit tracking with IRateLimitAwareProvider
/// - Centralized error handling
/// </summary>
[DataSource("finnhub", "Finnhub (free tier)", DataSourceType.Historical, DataSourceCategory.Free,
    Priority = 18, Description = "Historical OHLCV data via Finnhub free tier API")]
[ImplementsAdr("ADR-001", "Finnhub historical data provider implementation")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
[ImplementsAdr("ADR-005", "Attribute-based provider discovery")]
[RequiresCredential("FINNHUB_API_KEY",
    EnvironmentVariables = new[] { "FINNHUB_API_KEY", "FINNHUB__APIKEY" },
    DisplayName = "API Key",
    Description = "Finnhub API key from https://finnhub.io/dashboard")]
public sealed class FinnhubHistoricalDataProvider : BaseHistoricalDataProvider
{
    private const string BaseUrl = "https://finnhub.io/api/v1";

    private readonly string? _apiKey;


    public override string Name => "finnhub";
    public override string DisplayName => "Finnhub (free tier)";
    public override string Description => "Global equities with generous 60 calls/min free tier. Includes fundamentals, earnings, and news.";
    protected override string HttpClientName => HttpClientNames.FinnhubHistorical;



    public override int Priority => RuntimeOptions?.Priority ?? Meridian.Core.Config.BackfillProviderCatalog.FinnhubPriority;
    public override TimeSpan RateLimitDelay => RuntimeOptions?.Requests is { } requests
        ? TimeSpan.FromTicks((RuntimeOptions.Window ?? RateLimitWindow).Ticks / requests)
        : TimeSpan.FromSeconds(1); // 60 requests/minute = 1 second between requests
    public override int MaxRequestsPerWindow => RuntimeOptions?.Requests ?? Meridian.Core.Config.BackfillProviderCatalog.FinnhubPerMinute;
    public override TimeSpan RateLimitWindow => RuntimeOptions?.Window ?? TimeSpan.FromMinutes(1);

    /// <summary>
    /// Finnhub supplies split-adjusted daily candles and raw intraday candles.
    /// Wide market coverage: US, UK, DE, CA, AU, HK, JP, CN.
    /// </summary>
    public override HistoricalDataCapabilities Capabilities { get; } = new()
    {
        Intraday = true,
        Dividends = true,
        Splits = true,
        SupportedMarkets = ["US", "UK", "DE", "CA", "AU", "HK", "JP", "CN"]
    };


    /// <summary>
    /// Vendor candle resolutions. Use SupportedIntradayResolutions for the intraday API.
    /// </summary>
    public static IReadOnlyList<string> SupportedResolutions => ["1", "5", "15", "30", "60", "D", "W", "M"];

    public static IReadOnlyList<string> SupportedIntradayResolutions => ["1", "5", "15", "30", "60"];

    public FinnhubHistoricalDataProvider(string? apiKey = null, HttpClient? httpClient = null, ILogger? log = null, BackfillProviderRuntimeOptions? runtimeOptions = null)
        : base(httpClient, log, runtimeOptions: runtimeOptions)
    {
        _apiKey = apiKey ?? Environment.GetEnvironmentVariable("FINNHUB_API_KEY");

        Http.DefaultRequestHeaders.Add("User-Agent", "Meridian/1.0");
        Http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (!string.IsNullOrEmpty(_apiKey))
        {
            Http.DefaultRequestHeaders.Add("X-Finnhub-Token", _apiKey);
        }
    }

    public override async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(_apiKey))
        {
            Log.Warning("Finnhub API key not configured. Set FINNHUB_API_KEY environment variable or configure in settings.");
            return false;
        }

        try
        {
            // Quick health check with quote endpoint
            var url = $"{BaseUrl}/quote?symbol=AAPL&token={_apiKey}";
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

    /// <summary>Daily candles are split-adjusted.</summary>
    public override HistoricalPriceBasis DeclaredDailyPriceBasis => HistoricalPriceBasis.SplitAdjusted;

    public override async Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
    {
        var adjustedBars = await GetAdjustedDailyBarsAsync(symbol, from, to, ct).ConfigureAwait(false);
        return adjustedBars.Select(b => b.ToHistoricalBar()).ToList();
    }

    public override async Task<IReadOnlyList<AdjustedHistoricalBar>> GetAdjustedDailyBarsAsync(
        string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
    {
        symbol = ValidateCandleRequest(symbol);
        var end = to ?? DateOnly.FromDateTime(DateTime.UtcNow);
        var start = from ?? (end.Year == 1 ? DateOnly.MinValue : end.AddYears(-1));
        if (start > end)
            throw new ArgumentException("Finnhub daily start must precede or equal the end.");

        var first = new DateTimeOffset(start.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var last = new DateTimeOffset(end.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);
        var candles = await ReadCandlesAsync(symbol, "D", first.ToUnixTimeSeconds(), last.ToUnixTimeSeconds(), ct)
            .ConfigureAwait(false);

        var days = new SortedDictionary<DateOnly, AdjustedHistoricalBar>();
        foreach (var candle in candles)
        {
            ct.ThrowIfCancellationRequested();
            var date = DateOnly.FromDateTime(candle.Timestamp.UtcDateTime);
            if (date < start || date > end)
                continue;

            var bar = new AdjustedHistoricalBar(symbol, date, candle.Open, candle.High, candle.Low,
                candle.Close, candle.Volume, Name, date.DayNumber, PriceBasis: DeclaredDailyPriceBasis);
            if (!days.TryAdd(date, bar) && days[date] != bar)
                throw InvalidCandles(symbol, "conflicting daily candles for one session");
        }
        if (candles.Count > 0 && days.Count == 0)
            throw InvalidCandles(symbol, "no returned candle belongs to the requested window");
        return days.Values.ToArray();
    }

    /// <summary>Finnhub supplies unadjusted prices at minute resolutions.</summary>
    public HistoricalPriceBasis DeclaredIntradayPriceBasis => HistoricalPriceBasis.Raw;

    public async Task<IReadOnlyList<IntradayBar>> GetIntradayBarsAsync(
        string symbol, string resolution, DateTimeOffset? from, DateTimeOffset? to,
        CancellationToken ct = default)
        => (await AcquireIntradayAsync(symbol, resolution, from, to, ct).ConfigureAwait(false)).Bars;

    /// <summary>Fetch each intersecting UTC month and return evidence only after every window validates.</summary>
    public async Task<FinnhubIntradayAcquisition> AcquireIntradayAsync(
        string symbol, string resolution, DateTimeOffset? from, DateTimeOffset? to,
        CancellationToken ct = default)
    {
        symbol = ValidateCandleRequest(symbol);
        resolution = NormalizeResolution(resolution);
        if (!SupportedIntradayResolutions.Contains(resolution))
            throw new ArgumentException("Expected a Finnhub minute resolution.", nameof(resolution));

        var end = (to ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var start = from?.ToUniversalTime() ?? end.AddDays(-30);
        if (start > end || (end.Year - start.Year) * 12 + end.Month - start.Month >= 12)
            throw new ArgumentOutOfRangeException(nameof(from), "Supply ordered bounds spanning at most 12 UTC calendar months.");

        var interval = ResolutionToInterval(resolution);
        var windows = new List<FinnhubCandleWindow>();
        var bars = new List<IntradayBar>();
        // Unix-second endpoints are inclusive. Round the lower bound up, including before the epoch.
        var cursor = start.ToUnixTimeSeconds();
        if (DateTimeOffset.FromUnixTimeSeconds(cursor) < start)
            cursor++;
        var last = end.ToUnixTimeSeconds();
        while (cursor <= last)
        {
            ct.ThrowIfCancellationRequested();
            var first = DateTimeOffset.FromUnixTimeSeconds(cursor);
            var until = first.Year == end.Year && first.Month == end.Month
                ? last
                : new DateTimeOffset(first.Year, first.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(1).ToUnixTimeSeconds() - 1;
            try
            {
                var candles = await ReadCandlesAsync(symbol, resolution, cursor, until, ct).ConfigureAwait(false);
                var before = bars.Count;
                foreach (var candle in candles)
                {
                    ct.ThrowIfCancellationRequested();
                    if (candle.Timestamp < start || candle.Timestamp > end)
                        continue;
                    if (candle.Timestamp < first || candle.Timestamp.ToUnixTimeSeconds() > until)
                        throw InvalidCandles(symbol, "candle belongs to another requested window");

                    bars.Add(new IntradayBar(symbol, candle.Timestamp, interval, candle.Open, candle.High,
                        candle.Low, candle.Close, candle.Volume, Name));
                }
                if (candles.Count > 0 && bars.Count == before)
                    throw InvalidCandles(symbol, "no returned candle belongs to the requested window");

                windows.Add(new(first, DateTimeOffset.FromUnixTimeSeconds(until), candles.Count == 0, bars.Count - before));
            }
            catch (MeridianException ex)
            {
                ex.Data["FailedWindowStartUtc"] = first;
                ex.Data["ValidatedWindows"] = windows.ToArray();
                throw;
            }
            cursor = until + 1;
        }

        ct.ThrowIfCancellationRequested();
        return new(symbol, interval, start, end, DeclaredIntradayPriceBasis, windows.AsReadOnly(), bars.AsReadOnly());
    }

    private string ValidateCandleRequest(string symbol)
    {
        ThrowIfDisposed();
        ValidateSymbol(symbol);
        if (string.IsNullOrWhiteSpace(_apiKey))
            throw new InvalidOperationException("Finnhub API key is required.");
        return NormalizeSymbol(symbol);
    }

    private async Task<IReadOnlyList<Candle>> ReadCandlesAsync(
        string symbol, string resolution, long from, long to, CancellationToken ct)
    {
        // Authentication is already carried by X-Finnhub-Token. Keep credentials out of request URLs.
        var url = FormattableString.Invariant($"{BaseUrl}/stock/candle?symbol={Uri.EscapeDataString(symbol)}&resolution={resolution}&from={from}&to={to}");
        try
        {
            using var response = await ExecuteGetAsync(url, symbol, "candles", ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                await HandleHttpResponseOrThrowAsync(response, symbol, "candles", ct).ConfigureAwait(false);
            if (response.StatusCode != System.Net.HttpStatusCode.OK)
                throw InvalidCandles(symbol, "unexpected HTTP status");

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return DecodeCandles(json, symbol, ct);
        }
        catch (JsonException)
        {
            throw InvalidCandles(symbol, "malformed JSON");
        }
        catch (HttpRequestException)
        {
            throw new DataProviderException("Finnhub candle transport failure.", Name, symbol);
        }
    }

    private DataProviderException InvalidCandles(string symbol, string reason) =>
        new($"Invalid Finnhub candle response: {reason}.", Name, symbol);

    private sealed record Candle(DateTimeOffset Timestamp, decimal Open, decimal High, decimal Low, decimal Close, long Volume);

    private IReadOnlyList<Candle> DecodeCandles(string json, string symbol, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("error", out _)
            || !root.TryGetProperty("s", out var status) || status.ValueKind != JsonValueKind.String
            || status.GetString() is not ("ok" or "no_data"))
            throw InvalidCandles(symbol, "missing or unexpected status");

        var noData = status.GetString() == "no_data";
        JsonElement Column(string key)
        {
            if (!root.TryGetProperty(key, out var column) && noData)
                return default;
            if (column.ValueKind != JsonValueKind.Array || (noData && column.GetArrayLength() != 0))
                throw InvalidCandles(symbol, $"missing or inconsistent {key} array");
            return column;
        }

        var times = Column("t");
        var opens = Column("o");
        var highs = Column("h");
        var lows = Column("l");
        var closes = Column("c");
        var volumes = Column("v");
        if (noData)
            return [];

        var count = times.GetArrayLength();
        if (count == 0 || opens.GetArrayLength() != count || highs.GetArrayLength() != count
            || lows.GetArrayLength() != count || closes.GetArrayLength() != count || volumes.GetArrayLength() != count)
            throw InvalidCandles(symbol, "empty or unequal arrays");

        var rows = new SortedDictionary<long, Candle>();
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (times[i].ValueKind != JsonValueKind.Number || !times[i].TryGetInt64(out var seconds)
                || seconds < DateTimeOffset.MinValue.ToUnixTimeSeconds() || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
                throw InvalidCandles(symbol, "invalid Unix timestamp");

            if (!TryPrice(opens[i], out var open) || !TryPrice(highs[i], out var high)
                || !TryPrice(lows[i], out var low) || !TryPrice(closes[i], out var close)
                || !IsValidOhlc(open, high, low, close) || low > Math.Min(open, close) || high < Math.Max(open, close))
                throw InvalidCandles(symbol, "invalid OHLC");

            if (!TryVolume(volumes[i], out var volume))
                throw InvalidCandles(symbol, "volume must be a nonnegative whole count");

            var candle = new Candle(DateTimeOffset.FromUnixTimeSeconds(seconds), open, high, low, close, volume);
            if (!rows.TryAdd(seconds, candle) && rows[seconds] != candle)
                throw InvalidCandles(symbol, "conflicting observations at the same timestamp");
        }
        return rows.Values.ToArray();
    }

    private static bool TryPrice(JsonElement value, out decimal price)
    {
        price = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out price);
    }

    private static bool TryVolume(JsonElement value, out long volume)
    {
        volume = 0;
        if (value.ValueKind != JsonValueKind.Number)
            return false;
        if (value.TryGetInt64(out volume))
            return volume >= 0;

        // Accept whole counts written as 42.0, without decimal rounding of tiny fractional tails.
        var text = value.GetRawText().AsSpan();
        var point = text.IndexOf('.');
        return point > 0 && !text[(point + 1)..].ContainsAnyExcept('0')
            && long.TryParse(text[..point], NumberStyles.None, CultureInfo.InvariantCulture, out volume);
    }

    /// <summary>
    /// Get basic earnings data for a symbol.
    /// </summary>
    public async Task<IReadOnlyList<FinnhubEarning>> GetEarningsAsync(string symbol, CancellationToken ct = default)
    {
        ThrowIfDisposed();

        if (string.IsNullOrEmpty(_apiKey))
            throw new InvalidOperationException("Finnhub API key is required.");

        var normalizedSymbol = NormalizeSymbol(symbol);
        var url = $"{BaseUrl}/stock/earnings?symbol={normalizedSymbol}&token={_apiKey}";

        try
        {
            using var response = await ExecuteGetAsync(url, symbol, "earnings", ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return Array.Empty<FinnhubEarning>();
            }

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var data = DeserializeResponse<List<FinnhubEarning>>(json, symbol);

            return data ?? [];
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return Array.Empty<FinnhubEarning>();
        }
    }

    /// <summary>
    /// Get company profile data.
    /// </summary>
    public async Task<FinnhubCompanyProfile?> GetCompanyProfileAsync(string symbol, CancellationToken ct = default)
    {
        ThrowIfDisposed();

        if (string.IsNullOrEmpty(_apiKey))
            throw new InvalidOperationException("Finnhub API key is required.");

        var normalizedSymbol = NormalizeSymbol(symbol);
        var url = $"{BaseUrl}/stock/profile2?symbol={normalizedSymbol}&token={_apiKey}";

        try
        {
            using var response = await ExecuteGetAsync(url, symbol, "company profile", ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return DeserializeResponse<FinnhubCompanyProfile>(json, symbol);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }


    protected override string NormalizeSymbol(string symbol)
    {
        // Use centralized symbol normalization utility
        return SymbolNormalization.Normalize(symbol);
    }

    private static string NormalizeResolution(string resolution)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resolution);
        return resolution.ToUpperInvariant() switch
        {
            "1MIN" or "1M" or "1" => "1",
            "5MIN" or "5M" or "5" => "5",
            "15MIN" or "15M" or "15" => "15",
            "30MIN" or "30M" or "30" => "30",
            "60MIN" or "60M" or "1H" or "60" => "60",
            _ => resolution
        };
    }

    private static string ResolutionToInterval(string resolution)
    {
        return resolution switch
        {
            "1" => "1min",
            "5" => "5min",
            "15" => "15min",
            "30" => "30min",
            "60" => "1hour",
            _ => resolution
        };
    }
}

public sealed record FinnhubCandleWindow(DateTimeOffset FromUtc, DateTimeOffset ToUtc, bool NoData, int Retained);

public sealed record FinnhubIntradayAcquisition(
    string Symbol, string Interval, DateTimeOffset FromUtc, DateTimeOffset ToUtc, HistoricalPriceBasis PriceBasis,
    IReadOnlyList<FinnhubCandleWindow> Windows, IReadOnlyList<IntradayBar> Bars);

/// <summary>
/// Finnhub earnings data.
/// </summary>
public sealed record FinnhubEarning
{
    [JsonPropertyName("actual")]
    public decimal? Actual { get; init; }

    [JsonPropertyName("estimate")]
    public decimal? Estimate { get; init; }

    [JsonPropertyName("period")]
    public string? Period { get; init; }

    [JsonPropertyName("quarter")]
    public int? Quarter { get; init; }

    [JsonPropertyName("surprise")]
    public decimal? Surprise { get; init; }

    [JsonPropertyName("surprisePercent")]
    public decimal? SurprisePercent { get; init; }

    [JsonPropertyName("symbol")]
    public string? Symbol { get; init; }

    [JsonPropertyName("year")]
    public int? Year { get; init; }
}

/// <summary>
/// Finnhub company profile data.
/// </summary>
public sealed record FinnhubCompanyProfile
{
    [JsonPropertyName("country")]
    public string? Country { get; init; }

    [JsonPropertyName("currency")]
    public string? Currency { get; init; }

    [JsonPropertyName("exchange")]
    public string? Exchange { get; init; }

    [JsonPropertyName("finnhubIndustry")]
    public string? Industry { get; init; }

    [JsonPropertyName("ipo")]
    public string? IpoDate { get; init; }

    [JsonPropertyName("logo")]
    public string? LogoUrl { get; init; }

    [JsonPropertyName("marketCapitalization")]
    public decimal? MarketCap { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("phone")]
    public string? Phone { get; init; }

    [JsonPropertyName("shareOutstanding")]
    public decimal? SharesOutstanding { get; init; }

    [JsonPropertyName("ticker")]
    public string? Ticker { get; init; }

    [JsonPropertyName("weburl")]
    public string? WebUrl { get; init; }
}

