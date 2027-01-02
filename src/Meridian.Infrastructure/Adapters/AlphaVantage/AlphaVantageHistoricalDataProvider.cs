using System.Globalization;
using System.Text.Json;
using AlphaVantageQuotaConfig = Meridian.Core.Config.AlphaVantageQuotaConfig;
using Meridian.Core.Exceptions;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.DataSources;
using Meridian.Infrastructure.Http;
using Serilog;

namespace Meridian.Infrastructure.Adapters.AlphaVantage;

/// <summary>
/// Historical data provider using Alpha Vantage API (free tier with API key).
/// Unique capability: Intraday historical data (1, 5, 15, 30, 60 min intervals).
/// Coverage: US equities, global indices, forex, crypto.
/// Free tier: 25 requests/day (severely limited), 5 calls/minute.
/// Extends BaseHistoricalDataProvider for common functionality.
/// </summary>
[DataSource("alphavantage", "Alpha Vantage", DataSourceType.Historical, DataSourceCategory.Free,
    Priority = 25, Description = "Historical OHLCV data via Alpha Vantage API")]
[ImplementsAdr("ADR-001", "Alpha Vantage historical data provider implementation")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
[ImplementsAdr("ADR-005", "Attribute-based provider discovery")]
[RequiresCredential("ALPHA_VANTAGE_API_KEY",
    EnvironmentVariables = new[] { "ALPHA_VANTAGE_API_KEY", "ALPHAVANTAGE__APIKEY" },
    DisplayName = "API Key",
    Description = "Alpha Vantage API key from https://www.alphavantage.co/support/#api-key")]
public sealed partial class AlphaVantageHistoricalDataProvider : BaseHistoricalDataProvider
{
    private const string ApiBaseUrl = "https://www.alphavantage.co/query";

    private readonly string? _apiKey;
    private readonly RateLimiterRegistry _rateLimiterRegistry;
    private readonly RequestBudgetConfiguration? _quotaBudget;

    protected override RateLimiter RequestRateLimiter => string.IsNullOrWhiteSpace(_apiKey)
        ? RateLimiter
        : _rateLimiterRegistry.GetOrCreate(Name, _apiKey, "api-requests", _quotaBudget!);

    public override string Name => "alphavantage";
    public override string DisplayName => "Alpha Vantage";
    public override string Description => "US equities with unique intraday historical data support. Default free profile: 25 requests/day.";
    protected override string HttpClientName => HttpClientNames.AlphaVantageHistorical;

    public override int Priority => RuntimeOptions?.Priority ?? Meridian.Core.Config.BackfillProviderCatalog.AlphaVantagePriority; // Lower priority due to very limited free tier
    public override TimeSpan RateLimitDelay => _quotaBudget?.MinimumDelay ?? TimeSpan.FromSeconds(12);
    public override int MaxRequestsPerWindow => _quotaBudget?.Maximum ?? 5;
    public override TimeSpan RateLimitWindow => TimeSpan.FromMinutes(1);

    /// <summary>
    /// Alpha Vantage supports adjusted bars with intraday historical data (key differentiator).
    /// </summary>
    public override HistoricalDataCapabilities Capabilities { get; } = HistoricalDataCapabilities.BarsOnly with
    {
        Intraday = true
    };

    /// <summary>
    /// Supported intraday intervals.
    /// </summary>
    public static IReadOnlyList<string> SupportedIntervals => new[] { "1min", "5min", "15min", "30min", "60min" };

    public AlphaVantageHistoricalDataProvider(string? apiKey = null, HttpClient? httpClient = null, ILogger? log = null,
        RateLimiterRegistry? rateLimiterRegistry = null, AlphaVantageQuotaConfig? quotaConfig = null,
        BackfillProviderRuntimeOptions? runtimeOptions = null)
        : base(httpClient, log, timeProvider: rateLimiterRegistry?.TimeProvider, runtimeOptions: runtimeOptions)
    {
        _apiKey = apiKey ?? Environment.GetEnvironmentVariable("ALPHA_VANTAGE_API_KEY");
        _rateLimiterRegistry = rateLimiterRegistry ?? RateLimiterRegistry.Shared;
        _quotaBudget = ProviderQuotaBudgets.AlphaVantage(quotaConfig, runtimeOptions);

        // Add custom User-Agent
        if (!Http.DefaultRequestHeaders.Contains("User-Agent"))
        {
            Http.DefaultRequestHeaders.Add("User-Agent", "Meridian/1.0");
        }
    }

    public override async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_apiKey))
        {
            Log.Warning("Alpha Vantage API key not configured. Set ALPHA_VANTAGE_API_KEY environment variable or configure in settings.");
            return false;
        }

        try
        {
            // Quick health check with quote endpoint
            var url = $"{ApiBaseUrl}?function=GLOBAL_QUOTE&symbol=AAPL&apikey={_apiKey}";
            using var response = await ExecuteGetAsync(url, "AAPL", "availability", ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                return false;

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            // Check for rate limit error message in response
            return !json.Contains("Note") && !json.Contains("Thank you for using Alpha Vantage");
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

    /// <summary>Daily bars require validated split- and dividend-adjusted prices.</summary>
    public override HistoricalPriceBasis DeclaredDailyPriceBasis => HistoricalPriceBasis.FullyAdjusted;

    public override async Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(
        string symbol,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct = default)
    {
        var adjustedBars = await GetAdjustedDailyBarsAsync(symbol, from, to, ct).ConfigureAwait(false);
        var bars = new List<HistoricalBar>(adjustedBars.Count);
        foreach (var bar in adjustedBars)
        {
            ct.ThrowIfCancellationRequested();
            bars.Add(bar.ToHistoricalBar(preferAdjusted: true));
        }
        ct.ThrowIfCancellationRequested();
        return bars;
    }

    public override async Task<IReadOnlyList<AdjustedHistoricalBar>> GetAdjustedDailyBarsAsync(
        string symbol,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        ValidateSymbol(symbol);
        ValidateApiKey();
        if (from > to)
            throw new ArgumentException("Daily start must not follow end.", nameof(from));

        symbol = NormalizeSymbol(symbol);
        var url = $"{ApiBaseUrl}?function=TIME_SERIES_DAILY_ADJUSTED&symbol={Uri.EscapeDataString(symbol)}" +
            $"&outputsize=full&apikey={Uri.EscapeDataString(_apiKey!)}";

        try
        {
            var requestedAt = _rateLimiterRegistry.TimeProvider.GetUtcNow();
            var json = await ReadDailyResponseAsync(url, symbol, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var bars = ParseDailyResponse(document.RootElement, symbol, from, to, requestedAt, ct);
            bars.Sort((a, b) => a.SessionDate.CompareTo(b.SessionDate));
            ct.ThrowIfCancellationRequested();
            RecordHistoricalAccess("daily bars", refusal: null);
            return bars;
        }
        catch (HttpRequestException)
        {
            throw new DataProviderException("Alpha Vantage daily transport failure.", Name, symbol);
        }
        catch (JsonException)
        {
            throw new DataProviderException("Malformed Alpha Vantage daily response.", Name, symbol);
        }
        catch (OverflowException)
        {
            throw new DataProviderException("Alpha Vantage daily adjustment exceeds decimal range.", Name, symbol);
        }
    }

    private async Task<string> ReadDailyResponseAsync(string url, string symbol, CancellationToken ct)
    {
        using var response = await ExecuteGetAsync(url, symbol, "daily bars", ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!response.IsSuccessStatusCode)
        {
            // Keep vendor error bodies (which can echo credentials) out of shared diagnostics.
            response.Content.Dispose();
            response.Content = new StringContent(string.Empty);
            await HandleHttpResponseOrThrowAsync(response, symbol, "daily bars", ct).ConfigureAwait(false);
        }
        if (response.StatusCode != System.Net.HttpStatusCode.OK || response.Content.Headers.Contains("Content-Range"))
            throw new DataProviderException("Expected a complete Alpha Vantage daily response.", Name, symbol);

        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private void ValidateApiKey()
    {
        if (string.IsNullOrWhiteSpace(_apiKey))
            throw new InvalidOperationException("Alpha Vantage API key is required. Set ALPHA_VANTAGE_API_KEY environment variable.");
    }

    // Alpha Vantage answers HTTP 200 and puts any refusal in the body.
    protected override bool RefusesInResponseBody => true;

    // Its rate-limit message also mentions premium plans. Only this phrase says the endpoint needs one.
    private static bool IsPremiumRefusal(string text)
        => text.Contains("premium endpoint", StringComparison.OrdinalIgnoreCase);

    private List<AdjustedHistoricalBar> ParseDailyResponse(
        JsonElement root, string symbol, DateOnly? from, DateOnly? to, DateTimeOffset requestedAt, CancellationToken ct)
    {
        DataProviderException Invalid(string reason) => new($"Alpha Vantage daily: {reason}.", Name, symbol);

        if (root.ValueKind != JsonValueKind.Object)
            throw Invalid("expected an object");

        var info = Field(root, "Information") ?? "";
        if (IsPremiumRefusal(info))
        {
            RecordHistoricalAccess("daily bars", HistoricalAccessRefusal.PlanLimit);
            throw Invalid("premium endpoint access required");
        }
        if (root.TryGetProperty("Note", out _) || info.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
            || info.Contains("call frequency", StringComparison.OrdinalIgnoreCase))
            throw CreateRateLimitException($"Alpha Vantage rate limit exceeded for {symbol}", symbol);
        if (root.TryGetProperty("Error Message", out _) || root.TryGetProperty("Information", out _))
            throw Invalid("provider rejected request");

        if (!root.TryGetProperty("Meta Data", out var meta)
            || !string.Equals(Field(meta, "2. Symbol"), symbol, StringComparison.OrdinalIgnoreCase)
            || Field(meta, "4. Output Size") != "Full size"
            || (meta.TryGetProperty("1. Information", out _) &&
                Field(meta, "1. Information") != "Daily Time Series with Splits and Dividend Events"))
            throw Invalid("missing or inconsistent adjusted history metadata");

        if (!root.TryGetProperty("Time Series (Daily)", out var series) || series.ValueKind != JsonValueKind.Object)
            throw Invalid("missing or malformed daily series");

        // Without a resolvable exchange zone, wait until the day has
        // ended even at UTC-12 before treating a date as closed.
        var zone = Field(meta, "5. Time Zone");
        var today = DateOnly.FromDateTime(zone is not null && TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var exchange)
            ? TimeZoneInfo.ConvertTime(requestedAt, exchange).DateTime
            : requestedAt.AddHours(-12).UtcDateTime);
        DateOnly? latest = null;
        var bars = new List<AdjustedHistoricalBar>();
        foreach (var row in series.EnumerateObject())
        {
            ct.ThrowIfCancellationRequested();
            if (!DateOnly.TryParseExact(row.Name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var sessionDate))
                throw Invalid("invalid session date");

            if (latest is null || sessionDate > latest)
                latest = sessionDate;

            var price = row.Value;
            if (!DailyDecimal(price, "1. open", out var open) || !DailyDecimal(price, "2. high", out var high)
                || !DailyDecimal(price, "3. low", out var low) || !DailyDecimal(price, "4. close", out var close)
                || !IsValidOhlc(open, high, low, close) || low > Math.Min(open, close) || high < Math.Max(open, close)
                || !DailyDecimal(price, "5. adjusted close", out var adjClose) || adjClose <= 0
                || !DailyDecimal(price, "7. dividend amount", out var dividend) || dividend < 0
                || !DailyDecimal(price, "8. split coefficient", out var splitCoeff) || splitCoeff <= 0)
                throw Invalid("invalid OHLC, adjusted close or corporate action");

            long volume = 0;
            var hasVolume = price.TryGetProperty("6. volume", out var quantity) && quantity.ValueKind != JsonValueKind.Null;
            if (hasVolume && !long.TryParse(Field(price, "6. volume"), NumberStyles.None, CultureInfo.InvariantCulture, out volume))
                throw Invalid("invalid volume");

            // The event split alone cannot express cumulative dividend and split adjustments.
            var factor = adjClose / close;
            decimal Adjust(decimal value) => value == close ? adjClose : value * factor;
            var adjustedOpen = Adjust(open);
            var adjustedHigh = Adjust(high);
            var adjustedLow = Adjust(low);
            if (factor <= 0 || !IsValidOhlc(adjustedOpen, adjustedHigh, adjustedLow, adjClose)
                || adjustedLow > Math.Min(adjustedOpen, adjClose) || adjustedHigh < Math.Max(adjustedOpen, adjClose))
                throw Invalid("unrepresentable adjusted prices");

            // Validate the entire full-history response before admitting the requested slice.
            if (sessionDate < from || sessionDate > to)
                continue;

            bars.Add(new AdjustedHistoricalBar(
                Symbol: symbol,
                SessionDate: sessionDate,
                Open: open,
                High: high,
                Low: low,
                Close: close,
                Volume: volume,
                Source: Name,
                SequenceNumber: sessionDate.DayNumber,
                AdjustedOpen: adjustedOpen,
                AdjustedHigh: adjustedHigh,
                AdjustedLow: adjustedLow,
                AdjustedClose: adjClose,
                AdjustedVolume: null,
                SplitFactor: splitCoeff != 1m ? splitCoeff : null,
                DividendAmount: dividend > 0 ? dividend : null,
                PriceBasis: HistoricalPriceBasis.Raw,
                AdjustedPriceBasis: HistoricalPriceBasis.FullyAdjusted)
            {
                VolumeStatus = hasVolume ? VolumeAvailability.Available : VolumeAvailability.Unavailable,
                AggregateWindow = new(sessionDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), "1d", TimeSpan.FromDays(1), "daily", false)
                { IsPartial = sessionDate >= today }
            });
        }

        if (latest is null)
            throw Invalid("empty full history");
        if (meta.TryGetProperty("3. Last Refreshed", out _) &&
            (!DateOnly.TryParseExact(Field(meta, "3. Last Refreshed"), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var refreshed) || refreshed != latest))
            throw Invalid("last refresh date differs from newest session");

        return bars;
    }

    private static bool DailyDecimal(JsonElement row, string key, out decimal value)
    {
        // Decimal.TryParse can round a small dividend to zero or a split to one.
        var input = Field(row, key).AsSpan();
        var point = input.IndexOf('.');
        var scale = point < 0 ? 0 : input[(point + 1)..].TrimEnd('0').Length;
        return decimal.TryParse(input, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value)
            && value.Scale >= scale && !input.Contains('\0');
    }

    private static string NormalizeInterval(string interval)
    {
        return interval.ToLowerInvariant().Replace(" ", "") switch
        {
            "1m" or "1min" or "1minute" => "1min",
            "5m" or "5min" or "5minute" => "5min",
            "15m" or "15min" or "15minute" => "15min",
            "30m" or "30min" or "30minute" => "30min",
            "60m" or "60min" or "1h" or "1hour" => "60min",
            _ => interval.ToLowerInvariant()
        };
    }
}
