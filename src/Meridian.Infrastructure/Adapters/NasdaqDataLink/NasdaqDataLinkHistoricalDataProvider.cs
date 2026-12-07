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
using Meridian.Infrastructure.Resilience;
using Meridian.Infrastructure.Utilities;
using Serilog;

namespace Meridian.Infrastructure.Adapters.NasdaqDataLink;

/// <summary>
/// Historical data provider using Nasdaq Data Link (formerly Quandl).
/// Free tier: 50 calls/day, 300 calls/10 seconds.
/// Provides access to various datasets including WIKI (end-of-life) and premium datasets.
/// Extends BaseHistoricalDataProvider for common functionality.
/// </summary>
[DataSource("nasdaq", "Nasdaq Data Link (Quandl)", DataSourceType.Historical, DataSourceCategory.Aggregator,
    Priority = 30, Description = "Historical data via Nasdaq Data Link (formerly Quandl) API")]
[ImplementsAdr("ADR-001", "Nasdaq Data Link historical data provider implementation")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
[ImplementsAdr("ADR-005", "Attribute-based provider discovery")]
[RequiresCredential("NASDAQ_DATA_LINK_API_KEY",
    EnvironmentVariables = new[] { "NASDAQ_DATA_LINK_API_KEY", "NASDAQ__APIKEY" },
    Optional = true,
    DisplayName = "API Key",
    Description = "Nasdaq Data Link API key from https://data.nasdaq.com/account/profile")]
public sealed class NasdaqDataLinkHistoricalDataProvider : BaseHistoricalDataProvider
{
    private const string ApiBaseUrl = "https://data.nasdaq.com/api/v3";

    private readonly string? _apiKey;
    private readonly string _database;

    public override string Name => "nasdaq";
    internal bool IsWikiDataset => string.Equals(_database, "WIKI", StringComparison.Ordinal);
    internal bool UsesAnonymousFeed => string.IsNullOrWhiteSpace(_apiKey);
    public override string DisplayName => "Nasdaq Data Link (Quandl)";
    public override string Description => "Alternative and financial datasets from Nasdaq Data Link (formerly Quandl).";
    protected override string HttpClientName => HttpClientNames.NasdaqDataLinkHistorical;

    public override int Priority => RuntimeOptions?.Priority ?? Meridian.Core.Config.BackfillProviderCatalog.NasdaqPriority;
    public override TimeSpan RateLimitDelay => RuntimeOptions?.Requests is { } requests
        ? TimeSpan.FromTicks((RuntimeOptions.Window ?? RateLimitWindow).Ticks / requests)
        : TimeSpan.FromMilliseconds(100);
    public override int MaxRequestsPerWindow => RuntimeOptions?.Requests ?? 50;
    public override TimeSpan RateLimitWindow => RuntimeOptions?.Window ?? TimeSpan.FromDays(1);

    /// <summary>
    /// Nasdaq Data Link supports adjusted bars with corporate actions.
    /// </summary>
    public override HistoricalDataCapabilities Capabilities { get; } = HistoricalDataCapabilities.BarsOnly;

    /// <summary>
    /// Create a Nasdaq Data Link provider.
    /// </summary>
    /// <param name="apiKey">API key from data.nasdaq.com (optional but recommended)</param>
    /// <param name="database">Database to query (default: "WIKI" for legacy wiki prices, or use "EOD" for end-of-day)</param>
    /// <param name="httpClient">Optional HTTP client</param>
    /// <param name="log">Optional logger</param>
    public NasdaqDataLinkHistoricalDataProvider(
        string? apiKey = null,
        string database = "WIKI",
        HttpClient? httpClient = null,
        ILogger? log = null,
        BackfillProviderRuntimeOptions? runtimeOptions = null)
        : base(httpClient, log, runtimeOptions: runtimeOptions)
    {
        _apiKey = apiKey;
        _database = database;
    }

    /// <summary>
    /// Nasdaq Data Link expects uppercase symbols with dots replaced by underscores.
    /// </summary>
    protected override string NormalizeSymbol(string symbol)
    {
        return SymbolNormalization.NormalizeForNasdaqDataLink(symbol);
    }

    public override async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        try
        {
            var url = $"{ApiBaseUrl}/datasets/{_database}/AAPL/metadata.json";
            if (!string.IsNullOrEmpty(_apiKey))
                url += $"?api_key={_apiKey}";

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
        ct.ThrowIfCancellationRequested();

        var normalizedSymbol = NormalizeSymbol(symbol);
        var url = BuildRequestUrl(normalizedSymbol, from, to);

        Log.Information("Requesting Nasdaq Data Link history for {Symbol} ({Url})", symbol, RedactApiKey(url));

        try
        {
            var json = await ExecuteGetAndReadAsync(url, symbol, "daily bars", ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (json is null)
            {
                Log.Warning("Nasdaq Data Link: Symbol {Symbol} not found", symbol);
                return Array.Empty<AdjustedHistoricalBar>();
            }
            var result = DeserializeResponse<QuandlDatasetResponse>(json, symbol);

            var dataset = result?.Dataset;
            if (dataset?.Data is null)
                throw InvalidDataset(symbol, "missing dataset or observations");

            var bars = ParseDatasetResponse(dataset, symbol, normalizedSymbol, from, to, ct);
            ct.ThrowIfCancellationRequested();

            Log.Information("Fetched {Count} bars for {Symbol} from Nasdaq Data Link", bars.Count, symbol);
            return bars.OrderBy(b => b.SessionDate).ToList();
        }
        catch (JsonException ex)
        {
            Log.Error(ex, "Failed to parse Nasdaq Data Link response for {Symbol}", symbol);
            throw new InvalidOperationException($"Failed to parse Nasdaq Data Link data for {symbol}", ex);
        }
    }

    private string BuildRequestUrl(string normalizedSymbol, DateOnly? from, DateOnly? to)
    {
        var url = $"{ApiBaseUrl}/datasets/{_database}/{normalizedSymbol}.json";
        var queryParams = new List<string>();

        if (!string.IsNullOrEmpty(_apiKey))
            queryParams.Add($"api_key={_apiKey}");

        if (from.HasValue)
            queryParams.Add($"start_date={from.Value:yyyy-MM-dd}");

        if (to.HasValue)
            queryParams.Add($"end_date={to.Value:yyyy-MM-dd}");

        if (queryParams.Count > 0)
            url += "?" + string.Join("&", queryParams);

        return url;
    }

    private static string RedactApiKey(string url)
    {
        var tokenIndex = url.IndexOf("api_key=", StringComparison.OrdinalIgnoreCase);
        if (tokenIndex < 0)
        {
            return url;
        }

        var valueStart = tokenIndex + "api_key=".Length;
        var valueEnd = url.IndexOf('&', valueStart);
        if (valueEnd < 0)
        {
            valueEnd = url.Length;
        }

        return url.Substring(0, valueStart) + "REDACTED" + url.Substring(valueEnd);
    }

    protected override Task<HttpHandleResult> HandleHttpResponseAsync(
        HttpResponseMessage response, string symbol, string dataType, CancellationToken ct)
    {
        if (CorporateActionFetchResult.IsPartialResponse(response))
            throw InvalidDataset(symbol, "incomplete HTTP response");
        return base.HandleHttpResponseAsync(response, symbol, dataType, ct);
    }

    private List<AdjustedHistoricalBar> ParseDatasetResponse(
        QuandlDataset dataset, string symbol, string providerSymbol,
        DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        // A valid JSON envelope is not sufficient: Nasdaq's dataset identity
        // must agree with the requested database and provider-specific symbol.
        if (!string.Equals(dataset.DatabaseCode, _database, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(dataset.DatasetCode, providerSymbol, StringComparison.OrdinalIgnoreCase))
            throw InvalidDataset(symbol, "dataset identity does not match the request");
        if (!string.Equals(dataset.Frequency, "daily", StringComparison.OrdinalIgnoreCase))
            throw InvalidDataset(symbol, "missing or unsupported dataset frequency");

        var names = dataset.ColumnNames ?? [];
        var columns = BuildColumnIndex(names, symbol);
        string[] rawPrices = ["Open", "High", "Low", "Close"];
        string[] adjustedPrices = ["Adj. Open", "Adj. High", "Adj. Low", "Adj. Close"];
        if (!columns.ContainsKey("Date")
            || (!rawPrices.All(columns.ContainsKey) && !adjustedPrices.All(columns.ContainsKey)))
            throw InvalidDataset(symbol, "missing required daily price columns");

        var bars = new List<AdjustedHistoricalBar>();
        var sessions = new HashSet<DateOnly>();
        foreach (var row in dataset.Data!)
        {
            ct.ThrowIfCancellationRequested();
            if (row is null || row.Length != names.Length)
                throw InvalidDataset(symbol, "observation does not match the declared columns");
            if (!TryGetValue(row, columns, "Date", out var dateText)
                || !ProviderDateParsing.TryParseProviderDate(dateText, out var date))
                throw InvalidDataset(symbol, "invalid daily session date");

            // Do not demand valid prices from observations outside the requested range.
            if (from.HasValue && date < from.Value)
                continue;
            if (to.HasValue && date > to.Value)
                continue;
            if (!sessions.Add(date))
                throw InvalidDataset(symbol, "duplicate daily session date");
            bars.Add(ParseRow(row, columns, symbol, date));
        }

        return bars;
    }

    private Dictionary<string, int> BuildColumnIndex(string[] names, string symbol)
    {
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < names.Length; i++)
        {
            var name = names[i]?.Trim();
            if (string.IsNullOrWhiteSpace(name) || !index.TryAdd(name, i))
                throw InvalidDataset(symbol, "duplicate or unnamed dataset column");
        }
        return index;
    }

    private AdjustedHistoricalBar ParseRow(
        JsonElement[] row, Dictionary<string, int> columns, string symbol, DateOnly date)
    {
        var open = GetDecimalValue(row, columns, "Open");
        var high = GetDecimalValue(row, columns, "High");
        var low = GetDecimalValue(row, columns, "Low");
        var close = GetDecimalValue(row, columns, "Close");
        var volume = GetLongValue(row, columns, "Volume");
        var adjOpen = GetDecimalValue(row, columns, "Adj. Open");
        var adjHigh = GetDecimalValue(row, columns, "Adj. High");
        var adjLow = GetDecimalValue(row, columns, "Adj. Low");
        var adjClose = GetDecimalValue(row, columns, "Adj. Close");
        var adjVolume = GetLongValue(row, columns, "Adj. Volume");

        var rawComplete = open.HasValue && high.HasValue && low.HasValue && close.HasValue;
        var adjustedComplete = adjOpen.HasValue && adjHigh.HasValue && adjLow.HasValue && adjClose.HasValue;
        if (!rawComplete && !adjustedComplete)
            throw InvalidDataset(symbol, "no complete OHLC price set");
        if ((adjOpen.HasValue || adjHigh.HasValue || adjLow.HasValue || adjClose.HasValue)
            && !adjustedComplete)
            throw InvalidDataset(symbol, "partial adjusted OHLC price set");
        if (adjVolume is < 0)
            throw InvalidDataset(symbol, "invalid adjusted volume");

        if (!rawComplete)
        {
            // Select the complete alternative price set atomically; never borrow
            // individual raw components to construct an adjusted candle.
            open = adjOpen;
            high = adjHigh;
            low = adjLow;
            close = adjClose;
            volume = adjVolume ?? volume;
        }

        if (volume is null || volume < 0)
            throw InvalidDataset(symbol, "missing or invalid daily volume");
        if (!IsValidOhlc(open!.Value, high!.Value, low!.Value, close!.Value)
            || low > high || open < low || open > high || close < low || close > high)
            throw InvalidDataset(symbol, "inconsistent daily prices");
        if (adjustedComplete
            && (!IsValidOhlc(adjOpen!.Value, adjHigh!.Value, adjLow!.Value, adjClose!.Value)
                || adjLow > adjHigh || adjOpen < adjLow || adjOpen > adjHigh
                || adjClose < adjLow || adjClose > adjHigh))
            throw InvalidDataset(symbol, "inconsistent adjusted daily prices");

        var dividend = GetDecimalValue(row, columns, "Ex-Dividend");
        var splitRatio = GetDecimalValue(row, columns, "Split Ratio");
        if (splitRatio is <= 0 || dividend is < 0)
            throw InvalidDataset(symbol, "invalid corporate-action values");

        return new AdjustedHistoricalBar(
            Symbol: symbol.ToUpperInvariant(),
            SessionDate: date,
            Open: open.Value,
            High: high.Value,
            Low: low.Value,
            Close: close.Value,
            Volume: volume.Value,
            Source: Name,
            SequenceNumber: date.DayNumber,
            AdjustedOpen: adjOpen,
            AdjustedHigh: adjHigh,
            AdjustedLow: adjLow,
            AdjustedClose: adjClose,
            AdjustedVolume: adjVolume,
            SplitFactor: splitRatio != 1m ? splitRatio : null,
            DividendAmount: dividend > 0 ? dividend : null,
            // Arbitrary datasets cannot establish raw or adjusted price meaning
            // from column names alone.
            PriceBasis: HistoricalPriceBasis.Unknown,
            AdjustedPriceBasis: HistoricalPriceBasis.Unknown);
    }

    private static bool TryGetValue(JsonElement[] row, Dictionary<string, int> columns, string column, out string? value)
    {
        value = null;
        if (!columns.TryGetValue(column, out var index) || index >= row.Length
            || row[index].ValueKind != JsonValueKind.String)
            return false;

        value = row[index].GetString();
        return !string.IsNullOrWhiteSpace(value);
    }

    private static decimal? GetDecimalValue(JsonElement[] row, Dictionary<string, int> columns, string column)
    {
        if (!columns.TryGetValue(column, out var index) || index >= row.Length)
            return null;

        var element = row[index];
        decimal value;
        if (element.ValueKind == JsonValueKind.Number && element.TryGetDecimal(out value))
            return value;
        if (element.ValueKind == JsonValueKind.String
            && decimal.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            return value;
        return null;
    }

    private static long? GetLongValue(JsonElement[] row, Dictionary<string, int> columns, string column)
    {
        if (!columns.TryGetValue(column, out var index) || index >= row.Length)
            return null;

        var element = row[index];
        long value;
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out value))
            return value;
        if (element.ValueKind == JsonValueKind.String
            && long.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            return value;
        return null;
    }

    private DataProviderException InvalidDataset(string symbol, string reason)
        => new($"Nasdaq Data Link historical response rejected: {reason}.", provider: Name, symbol: symbol);

    private sealed class QuandlDatasetResponse
    {
        [JsonPropertyName("dataset")]
        public QuandlDataset? Dataset { get; set; }
    }

    private sealed class QuandlDataset
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("dataset_code")]
        public string? DatasetCode { get; set; }

        [JsonPropertyName("database_code")]
        public string? DatabaseCode { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("column_names")]
        public string[]? ColumnNames { get; set; }

        [JsonPropertyName("data")]
        public JsonElement[][]? Data { get; set; }

        [JsonPropertyName("start_date")]
        public string? StartDate { get; set; }

        [JsonPropertyName("end_date")]
        public string? EndDate { get; set; }

        [JsonPropertyName("frequency")]
        public string? Frequency { get; set; }
    }

}
