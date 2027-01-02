using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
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
using Meridian.ProviderSdk.Declarative;
using Serilog;

namespace Meridian.Infrastructure.Adapters.Polygon;

/// <summary>
/// Historical data provider using Polygon.io REST API (free tier with API key).
/// Provides high-quality OHLCV aggregates with trades, quotes, and reference data.
/// Aggregate admission covers US stocks.
/// Free tier: 5 API calls/minute, delayed data, 2 years history.
/// Extends BaseHistoricalDataProvider for common functionality including:
/// - HTTP resilience (retry, circuit breaker)
/// - Rate limit tracking with IRateLimitAwareProvider
/// - Centralized error handling
/// </summary>
[DataSource("polygon", "Polygon.io", DataSourceType.Historical, DataSourceCategory.Aggregator,
    Priority = 12, Description = "Split-adjusted OHLCV aggregates for US stocks")]
[ImplementsAdr("ADR-001", "Polygon.io historical data provider implementation")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
[ImplementsAdr("ADR-005", "Attribute-based provider discovery")]
[RequiresCredential("POLYGON_API_KEY",
    EnvironmentVariables = new[] { "POLYGON_API_KEY", "POLYGON__APIKEY" },
    DisplayName = "API Key",
    Description = "Polygon.io API key from https://polygon.io/dashboard/api-keys")]
public sealed partial class PolygonHistoricalDataProvider : BaseHistoricalDataProvider, IHistoricalDataProvider, IHistoricalAcquisitionEvidenceProvider
{
    private const string BaseUrl = PolygonEndpoints.RestBase;

    private readonly string? _apiKey;


    public override string Name => "polygon";
    public override string DisplayName => "Polygon.io (free tier)";
    public override string Description => "High-quality OHLCV aggregates for US equities with 2-year history on free tier.";
    protected override string HttpClientName => HttpClientNames.PolygonHistorical;

    // An HTTP success can still contain a provider error. Record an answer
    // only after all requested pages and symbols have passed admission.
    protected override bool RefusesInResponseBody => true;



    public override int Priority => RuntimeOptions?.Priority ?? Meridian.Core.Config.BackfillProviderCatalog.PolygonPriority;
    public override TimeSpan RateLimitDelay => RuntimeOptions?.Requests is { } requests
        ? TimeSpan.FromTicks((RuntimeOptions.Window ?? RateLimitWindow).Ticks / requests)
        : TimeSpan.FromSeconds(12); // 5 requests/minute = 12 seconds between requests
    public override int MaxRequestsPerWindow => RuntimeOptions?.Requests ?? Meridian.Core.Config.BackfillProviderCatalog.PolygonPerMinute;
    public override TimeSpan RateLimitWindow => RuntimeOptions?.Window ?? TimeSpan.FromMinutes(1);

    /// <summary>
    /// Polygon supports adjusted bars with intraday aggregates and corporate actions.
    /// </summary>
    public override HistoricalDataCapabilities Capabilities { get; } = HistoricalDataCapabilities.BarsOnly with
    {
        Intraday = true,
        Trades = true
    };


    public PolygonHistoricalDataProvider(string? apiKey = null, HttpClient? httpClient = null, ILogger? log = null,
        TimeProvider? timeProvider = null, BackfillProviderRuntimeOptions? runtimeOptions = null,
        IDeclarativeInstrumentWindowSource? windowSource = null, IDeclarativeConnectorEvidenceStore? evidence = null)
        : base(httpClient, log, timeProvider: timeProvider, runtimeOptions: runtimeOptions)
    {
        _windowSource = windowSource;
        _evidence = evidence;
        _clock = timeProvider ?? TimeProvider.System;
        _apiKey = apiKey ?? Environment.GetEnvironmentVariable("POLYGON_API_KEY");

        Http.DefaultRequestHeaders.Add("User-Agent", "Meridian/1.0");
        Http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public override async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(_apiKey))
        {
            Log.Warning("Polygon API key not configured. Set POLYGON_API_KEY environment variable or configure in settings.");
            return false;
        }

        try
        {
            // Quick health check with ticker details endpoint
            var url = $"{PolygonTickerProbe.Endpoint}?apiKey={Uri.EscapeDataString(_apiKey)}";
            using var response = await ExecuteGetAsync(url, "AAPL", "availability", ct,
                maxResponseBytes: PolygonTickerProbe.MaxResponseBytes).ConfigureAwait(false);
            return await PolygonTickerProbe.IsAnswerAsync(response, ct).ConfigureAwait(false);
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

    /// <summary>Daily aggregates are requested adjusted for splits only.</summary>
    public override HistoricalPriceBasis DeclaredDailyPriceBasis => HistoricalPriceBasis.SplitAdjusted;

    /// <summary>
    /// Get stock splits for a symbol.
    /// </summary>
    public async Task<IReadOnlyList<SplitInfo>> GetSplitsAsync(string symbol, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ValidateSymbol(symbol);

        if (string.IsNullOrEmpty(_apiKey))
            throw new InvalidOperationException("Polygon API key is required.");

        var normalizedSymbol = NormalizeSymbol(symbol);
        var url = $"{BaseUrl}/v3/reference/splits?ticker={normalizedSymbol}";

        var results = await GetAllPagesAsync<PolygonSplit>(url, symbol, "splits", ct).ConfigureAwait(false);
        return DistinctCorporateActions(results, s => s.Id, s =>
        {
            ct.ThrowIfCancellationRequested();
            return new SplitInfo(
                Symbol: symbol.ToUpperInvariant(),
                ExDate: DateOnly.ParseExact(s.ExecutionDate ?? s.ExDate ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture),
                SplitFrom: s.SplitFrom ?? 1,
                SplitTo: s.SplitTo ?? 1,
                Source: Name
            );
        }).OrderBy(s => s.ExDate).ToList();
    }

    /// <summary>
    /// Get dividends for a symbol.
    /// </summary>
    public async Task<IReadOnlyList<DividendInfo>> GetDividendsAsync(string symbol, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ValidateSymbol(symbol);

        if (string.IsNullOrEmpty(_apiKey))
            throw new InvalidOperationException("Polygon API key is required.");

        var normalizedSymbol = NormalizeSymbol(symbol);
        var url = $"{BaseUrl}/v3/reference/dividends?ticker={normalizedSymbol}";

        var results = await GetAllPagesAsync<PolygonDividend>(url, symbol, "dividends", ct).ConfigureAwait(false);
        return DistinctCorporateActions(results, d => d.Id, d =>
        {
            ct.ThrowIfCancellationRequested();
            return new DividendInfo(
                Symbol: symbol.ToUpperInvariant(),
                ExDate: DateOnly.ParseExact(d.ExDividendDate ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture),
                PaymentDate: !string.IsNullOrEmpty(d.PayDate) ? DateOnly.ParseExact(d.PayDate, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
                RecordDate: !string.IsNullOrEmpty(d.RecordDate) ? DateOnly.ParseExact(d.RecordDate, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
                Amount: d.CashAmount ?? 0,
                Currency: d.Currency ?? "USD",
                Type: ParseDividendType(d.DividendType),
                Source: Name
            );
        }).OrderBy(d => d.ExDate).ToList();
    }

    private static IEnumerable<TAction> DistinctCorporateActions<TSource, TAction>(
        IEnumerable<TSource> rows, Func<TSource, string?> getId, Func<TSource, TAction> map)
        where TAction : notnull
    {
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var seenValues = new HashSet<TAction>();
        foreach (var row in rows)
        {
            var id = getId(row);
            if (!string.IsNullOrWhiteSpace(id) && !seenIds.Add(id))
                continue;

            var action = map(row);
            if (!string.IsNullOrWhiteSpace(id) || seenValues.Add(action))
                yield return action;
        }
    }

    private async Task<IReadOnlyList<T>> GetAllPagesAsync<T>(
        string url, string symbol, string dataType, CancellationToken ct,
        PageBudget? budget = null, Action<PolygonResponse<T>, string>? inspect = null, int? stopAfter = null,
        bool observeMinuteRequest = false)
    {
        budget ??= new PageBudget();
        var results = new List<T>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        string? nextUrl = url;

        while (!string.IsNullOrWhiteSpace(nextUrl))
        {
            ct.ThrowIfCancellationRequested();
            if (++budget.Pages > 64 || nextUrl.Length > 8192)
                throw new PolygonRejectedException("pagination-budget-incomplete", symbol, "partial");
            if (nextUrl.StartsWith('?'))
                nextUrl = new Uri(new Uri(url), nextUrl).AbsoluteUri;
            var pageUri = PolygonPagination.GetAuthenticatedPageUri(nextUrl, _apiKey!);
            if (inspect is not null && visited.Count != 0)
            {
                // A multi-day range may advance its from bound. A raw minute
                // comparison is scoped to a single trade date on every page.
                var original = new Uri(url);
                if (!pageUri.Segments.Take(8).SequenceEqual(original.Segments.Take(8)) ||
                    observeMinuteRequest && (pageUri.AbsolutePath != original.AbsolutePath ||
                        System.Web.HttpUtility.ParseQueryString(pageUri.Query)["adjusted"] is { } adjustment &&
                        !string.Equals(adjustment, "false", StringComparison.OrdinalIgnoreCase)))
                    throw new PolygonRejectedException("continuation-window-mismatch", symbol);
            }
            if (!visited.Add(PolygonPagination.GetPageIdentity(pageUri)))
            {
                throw new PolygonRejectedException("repeated-cursor-incomplete", symbol, "partial");
            }

            var result = await ExecuteObservedGetAsync(pageUri.AbsoluteUri, symbol, dataType, ct,
                maxResponseBytes: 16 * 1024 * 1024, classify: observeMinuteRequest ? (sent, _) =>
                {
                    budget.LastRequestAt = sent;
                    return dataType;
                }
            : null).ConfigureAwait(false);
            using var response = result.Response;
            budget.LastResponseAt = result.ReceivedAt;
            if (!response.IsSuccessStatusCode)
            {
                await HandleHttpResponseOrThrowAsync(response, symbol, dataType, ct).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound && visited.Count == 1 && inspect is null)
                    return results;

                // The shared handler allows 404 for an initial empty lookup. A missing
                // continuation page cannot establish complete coverage of prior results.
                throw new DataProviderException(
                    $"Polygon pagination failed for {symbol}; {dataType} coverage is incomplete.",
                    provider: Name, symbol: symbol);
            }

            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.Contains("Content-Range"))
                throw new PolygonRejectedException("incomplete-http-page", symbol, "partial");

            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            budget.Bytes += bytes.Length;
            if (budget.Bytes > 64 * 1024 * 1024)
                throw new PolygonRejectedException("byte-budget-incomplete", symbol, "partial");
            PolygonResponse<T>? page;
            try
            {
                page = JsonSerializer.Deserialize<PolygonResponse<T>>(bytes, PageJson);
            }
            catch (JsonException)
            {
                throw new PolygonRejectedException("malformed-json", symbol);
            }
            if (page is null || page.NextUrl is not null && string.IsNullOrWhiteSpace(page.NextUrl))
                throw new PolygonRejectedException("malformed-page", symbol);
            if (page.Status == "NOT_AUTHORIZED")
                RecordHistoricalAccess(dataType, HistoricalAccessRefusal.NotPermitted, budget.LastResponseAt);
            if (page.Error.ValueKind != JsonValueKind.Undefined || page.Errors.ValueKind != JsonValueKind.Undefined)
                throw new PolygonRejectedException("provider-error", symbol);
            budget.Delayed |= page.Status == "DELAYED";
            budget.Rows += page.Results?.Count ?? 0;
            if (budget.Rows > 500_000 || page.Results?.Count > 50_000)
                throw new PolygonRejectedException("row-budget-incomplete", symbol, "partial");
            inspect?.Invoke(page, "sha256:" + Meridian.Contracts.Integrity.Sha256Digest.Compute(bytes));
            if ((!string.IsNullOrWhiteSpace(page.Status)
                    && !string.Equals(page.Status, "OK", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(page.Status, "DELAYED", StringComparison.OrdinalIgnoreCase))
                || page.Results is null && page.ResultsCount != 0)
            {
                throw new DataProviderException(
                    $"Polygon returned an unsuccessful or incomplete {dataType} response for {symbol}.",
                    provider: Name, symbol: symbol);
            }
            if (page.Results is not null)
                results.AddRange(page.Results);
            if (stopAfter is { } count && results.Count >= count)
                break;
            nextUrl = page.NextUrl;
        }

        ct.ThrowIfCancellationRequested();
        return results;
    }


    private static readonly JsonSerializerOptions PageJson = new() { AllowDuplicateProperties = false };

    private sealed class PageBudget
    {
        public DateTimeOffset LastRequestAt;
        public DateTimeOffset LastResponseAt;
        public bool Delayed;
        public int Pages;
        public int Rows;
        public int Bytes;
    }

    protected override string NormalizeSymbol(string symbol)
    {
        // Use centralized symbol normalization utility
        return SymbolNormalization.Normalize(symbol);
    }

    private static (int multiplier, string timespan) ParseInterval(string interval)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(interval);
        var normalized = interval.Trim().ToLowerInvariant();

        return normalized switch
        {
            "1min" or "1m" or "minute" => (1, "minute"),
            "5min" or "5m" => (5, "minute"),
            "15min" or "15m" => (15, "minute"),
            "30min" or "30m" => (30, "minute"),
            "1hour" or "1h" or "hour" => (1, "hour"),
            "4hour" or "4h" => (4, "hour"),
            _ => throw new ArgumentOutOfRangeException(nameof(interval), "Unsupported Polygon intraday interval.")
        };
    }

    private static DividendType ParseDividendType(string? type)
    {
        return type?.ToLowerInvariant() switch
        {
            "cd" or "regular" => DividendType.Regular,
            "sc" or "special" => DividendType.Special,
            "lt" or "return" => DividendType.Return,
            "lq" or "liquidation" => DividendType.Liquidation,
            _ => DividendType.Regular
        };
    }



    private sealed class PolygonResponse<T>
    {
        [JsonPropertyName("ticker")]
        public string? Ticker { get; set; }

        [JsonPropertyName("request_id")]
        public string? RequestId { get; set; }

        [JsonPropertyName("queryCount")]
        public int? QueryCount { get; set; }

        [JsonPropertyName("adjusted")]
        public bool? Adjusted { get; set; }

        [JsonPropertyName("results")]
        public List<T>? Results { get; set; }

        [JsonPropertyName("next_url")]
        public string? NextUrl { get; set; }

        [JsonPropertyName("status")]
        public string? Status { get; set; }

        [JsonPropertyName("error")]
        public JsonElement Error { get; set; }

        [JsonPropertyName("errors")]
        public JsonElement Errors { get; set; }

        [JsonPropertyName("count")]
        public int? Count { get; set; }

        [JsonPropertyName("resultsCount")]
        public int? ResultsCount { get; set; }
    }

    // Parse against the integer contract directly. A decimal conversion can underflow a
    // fractional token to zero before validation. Integral forms such as 100.00 are valid.
    private sealed class WholeVolumeConverter : JsonConverter<long?>
    {
        public override long? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
            => reader.TokenType == JsonTokenType.Number && reader.ValueSpan.Length <= 64 &&
                long.TryParse(reader.ValueSpan, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var volume)
                    ? volume : null;

        public override void Write(Utf8JsonWriter writer, long? value, JsonSerializerOptions options)
            => throw new NotSupportedException();
    }

    private sealed record PolygonAggregate
    {
        [JsonPropertyName("otc")]
        public bool? Otc { get; set; }

        [JsonPropertyName("o")]
        public decimal Open { get; set; }

        [JsonPropertyName("h")]
        public decimal High { get; set; }

        [JsonPropertyName("l")]
        public decimal Low { get; set; }

        [JsonPropertyName("c")]
        public decimal Close { get; set; }

        [JsonPropertyName("v")]
        [JsonConverter(typeof(WholeVolumeConverter))]
        public long? Volume { get; set; }

        [JsonPropertyName("vw")]
        public decimal? VWAP { get; set; }

        [JsonPropertyName("t")]
        public required long Timestamp { get; set; }

        [JsonPropertyName("n")]
        public int? NumberOfTrades { get; set; }
    }

    private sealed class PolygonSplit
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("execution_date")]
        public string? ExecutionDate { get; set; }

        [JsonPropertyName("ex_date")]
        public string? ExDate { get; set; }

        [JsonPropertyName("split_from")]
        public decimal? SplitFrom { get; set; }

        [JsonPropertyName("split_to")]
        public decimal? SplitTo { get; set; }

        [JsonPropertyName("ticker")]
        public string? Ticker { get; set; }
    }

    private sealed class PolygonDividend
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("cash_amount")]
        public decimal? CashAmount { get; set; }

        [JsonPropertyName("currency")]
        public string? Currency { get; set; }

        [JsonPropertyName("declaration_date")]
        public string? DeclarationDate { get; set; }

        [JsonPropertyName("dividend_type")]
        public string? DividendType { get; set; }

        [JsonPropertyName("ex_dividend_date")]
        public string? ExDividendDate { get; set; }

        [JsonPropertyName("frequency")]
        public int? Frequency { get; set; }

        [JsonPropertyName("pay_date")]
        public string? PayDate { get; set; }

        [JsonPropertyName("record_date")]
        public string? RecordDate { get; set; }

        [JsonPropertyName("ticker")]
        public string? Ticker { get; set; }
    }

}
