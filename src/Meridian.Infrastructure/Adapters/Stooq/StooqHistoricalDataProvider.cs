using System.Globalization;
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

namespace Meridian.Infrastructure.Adapters.Stooq;

/// <summary>
/// Pulls free end-of-day historical bars from Stooq (https://stooq.pl).
/// Extends BaseHistoricalDataProvider for common functionality.
/// </summary>
[DataSource("stooq", "Stooq (free EOD)", DataSourceType.Historical, DataSourceCategory.Free,
    Priority = 15, Description = "Free end-of-day OHLCV data from Stooq")]
[ImplementsAdr("ADR-001", "Stooq historical data provider implementation")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
[ImplementsAdr("ADR-005", "Attribute-based provider discovery")]
public sealed class StooqHistoricalDataProvider : BaseHistoricalDataProvider
{
    private const string BaseUrl = "https://stooq.pl/q/d/l";

    public override string Name => "stooq";
    public override string DisplayName => "Stooq (free EOD)";
    public override string Description => "Free daily OHLCV from stooq.pl (equities/ETFs, US suffix).";
    protected override string HttpClientName => HttpClientNames.StooqHistorical;

    // Stooq has no documented rate limits, use conservative defaults
    public override int Priority => RuntimeOptions?.Priority ?? Meridian.Core.Config.BackfillProviderCatalog.StooqPriority;

    public StooqHistoricalDataProvider(HttpClient? httpClient = null, ILogger? log = null, BackfillProviderRuntimeOptions? runtimeOptions = null)
        : base(httpClient, log, runtimeOptions: runtimeOptions)
    {
    }

    internal StooqHistoricalDataProvider(
        HttpClient? httpClient,
        ILogger? log,
        bool enableResilience)
        : base(httpClient, log, enableResilience)
    {
    }

    /// <summary>
    /// Stooq uses lowercase symbols with dots replaced by dashes.
    /// </summary>
    protected override string NormalizeSymbol(string symbol)
    {
        return SymbolNormalization.NormalizeForStooq(symbol);
    }

    public override async Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(
        string symbol,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ValidateSymbol(symbol);

        var normalizedSymbol = NormalizeSymbol(symbol);
        var providerSymbol = normalizedSymbol.EndsWith(".us", StringComparison.OrdinalIgnoreCase)
            ? normalizedSymbol
            : $"{normalizedSymbol}.us";
        var url = $"{BaseUrl}/?s={providerSymbol}&i=d";

        Log.Information("Requesting Stooq history for {Symbol} ({Url})", symbol, url);
        var csv = await ExecuteGetAndReadAsync(url, symbol, "daily bars", ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (csv is null)
            return Array.Empty<HistoricalBar>();
        var bars = ParseCsvResponse(csv, symbol, from, to, ct);
        ct.ThrowIfCancellationRequested();

        Log.Information("Fetched {Count} bars for {Symbol} from Stooq", bars.Count, symbol);
        return bars.OrderBy(b => b.SessionDate).ToArray();
    }

    protected override Task<HttpHandleResult> HandleHttpResponseAsync(
        HttpResponseMessage response, string symbol, string dataType, CancellationToken ct)
    {
        if (CorporateActionFetchResult.IsPartialResponse(response))
            throw InvalidCsv(symbol, "incomplete HTTP response");
        return base.HandleHttpResponseAsync(response, symbol, dataType, ct);
    }

    private List<HistoricalBar> ParseCsvResponse(
        string csv, string symbol, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        // Stooq explicitly uses N/D (and sometimes "No data") for absent history.
        // Every other non-CSV payload is unverified, not a successful empty dataset.
        var responseText = csv.Trim();
        if (string.Equals(responseText, "N/D", StringComparison.OrdinalIgnoreCase)
            || string.Equals(responseText, "No data", StringComparison.OrdinalIgnoreCase))
            return [];

        using var reader = new StringReader(csv);
        var header = reader.ReadLine()?.TrimStart('\uFEFF');
        string[] expectedColumns = ["Date", "Open", "High", "Low", "Close", "Volume"];
        if (header is null || !header.Split(',', StringSplitOptions.TrimEntries)
                .SequenceEqual(expectedColumns, StringComparer.OrdinalIgnoreCase))
            throw InvalidCsv(symbol, "invalid CSV header");

        var bars = new List<HistoricalBar>();
        var sessions = new HashSet<DateOnly>();
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var parts = line.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length != expectedColumns.Length)
                throw InvalidCsv(symbol, "invalid CSV column count");
            if (!ProviderDateParsing.TryParseProviderDate(parts[0], out var date))
                throw InvalidCsv(symbol, "invalid session date");

            // Stooq can return a wider history than requested. Unrequested records
            // cannot affect the completeness of the requested observation window.
            if (from is not null && date < from.Value)
                continue;
            if (to is not null && date > to.Value)
                continue;

            if (!sessions.Add(date))
                throw InvalidCsv(symbol, "duplicate session date");
            if (!decimal.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var open)
                || !decimal.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var high)
                || !decimal.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var low)
                || !decimal.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var close)
                || !long.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var volume)
                || volume < 0)
                throw InvalidCsv(symbol, "invalid OHLCV value");

            if (!IsValidOhlc(open, high, low, close)
                || low > high || open < low || open > high || close < low || close > high)
                throw InvalidCsv(symbol, "inconsistent OHLC prices");

            bars.Add(new HistoricalBar(
                Symbol: symbol.ToUpperInvariant(),
                SessionDate: date,
                Open: open,
                High: high,
                Low: low,
                Close: close,
                Volume: volume,
                Source: Name,
                SequenceNumber: date.DayNumber,
                // The CSV response does not establish an adjustment basis.
                PriceBasis: HistoricalPriceBasis.Unknown));
        }

        return bars;
    }

    private DataProviderException InvalidCsv(string symbol, string reason)
        => new($"Stooq historical response rejected: {reason}.", provider: Name, symbol: symbol);

}
