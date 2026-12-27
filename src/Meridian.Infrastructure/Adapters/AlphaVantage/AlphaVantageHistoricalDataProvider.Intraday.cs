using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Exceptions;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.DataSources;

namespace Meridian.Infrastructure.Adapters.AlphaVantage;

public sealed record AlphaVantageIntradayPolicy(
    HistoricalPriceBasis PriceBasis = HistoricalPriceBasis.FullyAdjusted,
    bool ExtendedHours = true);

/// <summary>One validated response. Null Month denotes the vendor's rolling feed.</summary>
public sealed record AlphaVantageWindowEvidence(
    string? Month, string SourceTimeZone, DateTimeOffset RetrievedAtUtc,
    int Received, int InRange, DateTimeOffset? FirstUtc, DateTimeOffset? LastUtc);

/// <summary>Request evidence travels with the result. A successful request does not prove gap-free trading.</summary>
public sealed record AlphaVantageIntradayAcquisition(
    string Symbol, string Interval, DateTimeOffset? From, DateTimeOffset? To,
    AlphaVantageIntradayPolicy Policy, IReadOnlyList<AlphaVantageWindowEvidence> Windows,
    IReadOnlyList<IntradayBar> Bars);

public sealed partial class AlphaVantageHistoricalDataProvider
{
    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    public async Task<IReadOnlyList<IntradayBar>> GetIntradayBarsAsync(
        string symbol, string interval, DateTimeOffset? from, DateTimeOffset? to,
        CancellationToken ct = default)
        => (await AcquireIntradayAsync(symbol, interval, from, to, new(), ct).ConfigureAwait(false)).Bars;

    /// <summary>Retrieve inclusive UTC instants in Eastern calendar months, or the rolling feed with neither bound.</summary>
    public async Task<AlphaVantageIntradayAcquisition> AcquireIntradayAsync(
        string symbol, string interval, DateTimeOffset? from, DateTimeOffset? to,
        AlphaVantageIntradayPolicy policy, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ValidateSymbol(symbol);
        ValidateApiKey();
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.PriceBasis is not (HistoricalPriceBasis.Raw or HistoricalPriceBasis.FullyAdjusted))
            throw new ArgumentOutOfRangeException(nameof(policy));

        interval = NormalizeInterval(interval);
        if (!SupportedIntervals.Contains(interval))
            throw new ArgumentException($"Unsupported interval: {interval}", nameof(interval));

        symbol = NormalizeSymbol(symbol);
        var adjusted = policy.PriceBasis == HistoricalPriceBasis.Raw ? "false" : "true";
        var extended = policy.ExtendedHours ? "true" : "false";
        var query = $"{ApiBaseUrl}?function=TIME_SERIES_INTRADAY&symbol={Uri.EscapeDataString(symbol)}" +
            $"&interval={interval}&outputsize=full&adjusted={adjusted}&extended_hours={extended}&apikey={Uri.EscapeDataString(_apiKey!)}";

        var windows = new List<AlphaVantageWindowEvidence>();
        var bars = new List<IntradayBar>();
        foreach (var month in RequestMonths(from, to))
        {
            ct.ThrowIfCancellationRequested();
            var url = month is null ? query : $"{query}&month={month}";
            try
            {
                var json = await ReadWindowAsync(url, symbol, ct).ConfigureAwait(false);
                var window = DecodeWindow(json, symbol, interval, month, from, to, policy, bars, ct);
                windows.Add(window);
                Log.Information("Alpha Vantage {Symbol} {Interval} {Month} {Policy}: {Received} received, {InRange} retained",
                    symbol, interval, month, policy, window.Received, window.InRange);
            }
            catch (Exception ex) when (ex is JsonException or HttpRequestException or MeridianException)
            {
                // Neither raw provider diagnostics nor request URIs belong in retained evidence.
                var failure = ex switch
                {
                    JsonException => new DataProviderException("Invalid Alpha Vantage intraday JSON.", Name, symbol),
                    HttpRequestException => new DataProviderException("Alpha Vantage intraday transport failure.", Name, symbol),
                    _ => ex
                };
                failure.Data["FailedWindow"] = month ?? "rolling";
                failure.Data["ValidatedWindows"] = windows.ToArray();
                if (failure != ex)
                    throw failure;
                throw;
            }
        }

        ct.ThrowIfCancellationRequested();
        bars.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
        return new(symbol, interval, from, to, policy, windows.AsReadOnly(), bars.AsReadOnly());
    }

    private async Task<string> ReadWindowAsync(string url, string symbol, CancellationToken ct)
    {
        using var response = await ExecuteGetAsync(url, symbol, "intraday bars", ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // The shared HTTP handler logs error bodies, which can echo the API key.
            response.Content.Dispose();
            response.Content = new StringContent(string.Empty);
            await HandleHttpResponseOrThrowAsync(response, symbol, "intraday bars", ct).ConfigureAwait(false);
            throw new DataProviderException("Alpha Vantage intraday resource not found.", Name, symbol);
        }

        if (response.StatusCode != System.Net.HttpStatusCode.OK)
            throw new DataProviderException("Unexpected Alpha Vantage intraday HTTP status.", Name, symbol);
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private static IEnumerable<string?> RequestMonths(DateTimeOffset? from, DateTimeOffset? to)
    {
        if (from is null && to is null)
        {
            yield return null;
            yield break;
        }

        if (from is null || to is null || from > to)
            throw new ArgumentException("Supply both ordered intraday bounds or neither.");

        static DateOnly Month(DateTimeOffset instant)
        {
            var local = TimeZoneInfo.ConvertTime(instant, Eastern);
            return new DateOnly(local.Year, local.Month, 1);
        }

        var first = Month(from.Value);
        var last = Month(to.Value);
        if (first.Year < 2000 || (last.Year - first.Year) * 12 + last.Month - first.Month >= 12)
            throw new ArgumentOutOfRangeException(nameof(from), "Request up to 12 Eastern months starting January 2000 or later.");

        for (var current = first; ; current = current.AddMonths(1))
        {
            yield return current.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            if (current == last)
                yield break;
        }
    }

    private AlphaVantageWindowEvidence DecodeWindow(
        string json, string symbol, string interval, string? month, DateTimeOffset? from,
        DateTimeOffset? to, AlphaVantageIntradayPolicy policy, List<IntradayBar> bars, CancellationToken ct)
    {
        DataProviderException Invalid(string reason) =>
            new($"Alpha Vantage intraday ({month ?? "rolling"}): {reason}.", Name, symbol);

        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw Invalid("expected an object");

        var info = Field(root, "Information") ?? "";
        if (IsPremiumRefusal(info))
            RecordHistoricalAccess("intraday bars", HistoricalAccessRefusal.PlanLimit);
        if (root.TryGetProperty("Note", out _) || info.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
            || info.Contains("call frequency", StringComparison.OrdinalIgnoreCase))
            throw CreateRateLimitException($"Alpha Vantage rate limit exceeded for {symbol}", symbol);
        if (root.TryGetProperty("Error Message", out _) || root.TryGetProperty("Information", out _))
            throw Invalid("provider rejected request or entitlement");

        if (!root.TryGetProperty("Meta Data", out var meta)
            || !string.Equals(Field(meta, "2. Symbol"), symbol, StringComparison.OrdinalIgnoreCase)
            || Field(meta, "4. Interval") != interval
            || Field(meta, "5. Output Size") != "Full size"
            || Field(meta, "6. Time Zone") is not ("US/Eastern" or "America/New_York"))
            throw Invalid("missing or inconsistent acquisition metadata");

        if (!root.TryGetProperty($"Time Series ({interval})", out var series) || series.ValueKind != JsonValueKind.Object)
            throw Invalid("missing or malformed interval series");
        RecordHistoricalAccess("intraday bars", refusal: null);

        var received = 0;
        var start = bars.Count;
        DateTimeOffset? first = null, last = null;
        foreach (var row in series.EnumerateObject())
        {
            ct.ThrowIfCancellationRequested();
            if (!DateTime.TryParseExact(row.Name, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var local) || Eastern.IsInvalidTime(local) || Eastern.IsAmbiguousTime(local)
                || (month != null && !row.Name.StartsWith(month, StringComparison.Ordinal)))
                throw Invalid("invalid, ambiguous or out-of-month timestamp");

            if (!policy.ExtendedHours && (local.TimeOfDay < new TimeSpan(9, 30, 0) || local.Hour >= 16))
                throw Invalid("observation outside regular session hours");

            var timestamp = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, Eastern));
            var price = row.Value;
            if (!Price(price, "1. open", out var open) || !Price(price, "2. high", out var high)
                || !Price(price, "3. low", out var low) || !Price(price, "4. close", out var close)
                || !IsValidOhlc(open, high, low, close) || low > Math.Min(open, close) || high < Math.Max(open, close)
                || !long.TryParse(Field(price, "5. volume"), NumberStyles.None, CultureInfo.InvariantCulture, out var volume))
                throw Invalid("invalid OHLC or volume");

            received++;
            if (timestamp < from || timestamp > to)
                continue;

            bars.Add(new IntradayBar(symbol, timestamp, interval, open, high, low, close, volume, Name));
            if (first is null || timestamp < first)
                first = timestamp;
            if (last is null || timestamp > last)
                last = timestamp;
        }

        return new(month, Field(meta, "6. Time Zone")!, _rateLimiterRegistry.TimeProvider.GetUtcNow(),
            received, bars.Count - start, first, last);
    }

    private static string? Field(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var field)
            && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static bool Price(JsonElement row, string key, out decimal value) =>
        decimal.TryParse(Field(row, key), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);
}
