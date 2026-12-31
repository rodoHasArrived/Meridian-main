using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Infrastructure.Resilience;

namespace Meridian.Infrastructure.Adapters.Fred;

/// <summary>A date-level provider assertion, not an original publication timestamp or release date.</summary>
public sealed record FredAsOfObservation(DateOnly ObservationDate, DateOnly RealtimeStart,
    DateOnly RealtimeEnd, string OriginalValue, decimal? Value);

/// <summary>Exact source response retained separately from normalized observations.</summary>
public sealed record FredAsOfResponseEvidence(string RawJson, string Sha256);

/// <summary>A completed native-level, date-level economic snapshot. Not an executable price or contractual fixing.</summary>
public sealed record FredAsOfEconomicSnapshot(string SeriesId, DateOnly From, DateOnly Through,
    DateOnly AsOf, string NativeUnits, string NativeFrequency, string SeasonalAdjustment,
    DateTimeOffset RetrievedAt, IReadOnlyList<FredAsOfObservation> Observations,
    FredAsOfResponseEvidence Metadata, IReadOnlyList<FredAsOfResponseEvidence> Pages);

public sealed partial class FredHistoricalDataProvider
{
    private const int AsOfMaxPages = 100;

    /// <summary>
    /// Acquires an explicitly dated ALFRED snapshot at native frequency and untransformed levels.
    /// Returns only when all pages have passed admission. No latest-data fallback, same-day
    /// intraday guarantee, publication-time inference, or contractual source authority is implied.
    /// </summary>
    public async Task<FredAsOfEconomicSnapshot> GetAsOfEconomicSnapshotAsync(string seriesId,
        DateOnly from, DateOnly through, DateOnly asOf, int pageSize = 10000,
        TimeProvider? timeProvider = null, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ValidateSymbol(seriesId);
        ct.ThrowIfCancellationRequested();
        var clock = timeProvider ?? TimeProvider.System;
        if (from == default || through < from || asOf < through
            || asOf >= DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime))
            throw new ArgumentException("An explicit completed historical date and valid observation window are required.");
        if (pageSize is < 1 or > 100000)
            throw new ArgumentOutOfRangeException(nameof(pageSize));
        if (string.IsNullOrWhiteSpace(_apiKey))
            throw new InvalidOperationException("FRED API key is required.");

        var series = NormalizeSymbol(seriesId);
        var metadata = await ReadSeriesDayAsync(series, asOf, ct).ConfigureAwait(false);
        return await ReadSnapshotAsync(metadata, from, through, pageSize, AsOfMaxPages, clock, ct).ConfigureAwait(false);
    }

    private sealed record SeriesDay(string Series, DateOnly Day, string Units, string Frequency,
        string SeasonalAdjustment, string Json);

    private static string RealtimeQuery(DateOnly day)
        => $"&realtime_start={AsOfDateText(day)}&realtime_end={AsOfDateText(day)}";

    private async Task<SeriesDay> ReadSeriesDayAsync(string series, DateOnly asOf, CancellationToken ct)
    {
        var metadataUrl = $"{ApiBaseUrl}/series?series_id={Uri.EscapeDataString(series)}"
            + $"&api_key={Uri.EscapeDataString(_apiKey!)}&file_type=json"
            + RealtimeQuery(asOf);
        var metadataJson = await ReadAsOfResponseAsync(metadataUrl, series, "as-of metadata", ct).ConfigureAwait(false);
        using var metadataDoc = ParseSnapshotJson(metadataJson);
        var metadataRoot = metadataDoc.RootElement;
        RequireAsOfDay(metadataRoot, asOf);
        var metadataRows = RequireAsOfArray(metadataRoot, "seriess");
        if (metadataRows.GetArrayLength() != 1)
            throw new InvalidDataException("FRED did not return exactly one historical series definition.");
        var metadata = metadataRows[0];
        if (!string.Equals(RequireAsOfString(metadata, "id"), series, StringComparison.Ordinal))
            throw new InvalidDataException("FRED returned a different series identity.");
        RequireAsOfDay(metadata, asOf);
        var units = RequireAsOfString(metadata, "units");
        var frequency = RequireAsOfString(metadata, "frequency");
        var seasonal = RequireAsOfString(metadata, "seasonal_adjustment");

        return new(series, asOf, units, frequency, seasonal, metadataJson);
    }

    private async Task<FredAsOfEconomicSnapshot> ReadSnapshotAsync(SeriesDay metadata,
        DateOnly from, DateOnly through, int pageSize, int maxPages, TimeProvider clock, CancellationToken ct)
    {
        var (series, asOf, units, frequency, seasonal, metadataJson) = metadata;
        var observations = new List<FredAsOfObservation>();
        var pages = new List<FredAsOfResponseEvidence>();
        int? total = null;
        var offset = 0;
        DateOnly? previous = null;
        var url = BuildRequestUrl(series, from, through) + RealtimeQuery(asOf) + "&output_type=1&units=lin";
        for (var page = 0; page < maxPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            var pageUrl = url + $"&limit={pageSize.ToString(CultureInfo.InvariantCulture)}"
                + $"&offset={offset.ToString(CultureInfo.InvariantCulture)}";
            var json = await ReadAsOfResponseAsync(pageUrl, series, "as-of observations", ct).ConfigureAwait(false);
            using var document = ParseSnapshotJson(json);
            var root = document.RootElement;
            RequireAsOfDay(root, asOf);
            if ((root.TryGetProperty("series_id", out _) && RequireAsOfString(root, "series_id") != series)
                || RequireAsOfDate(root, "observation_start") != from
                || RequireAsOfDate(root, "observation_end") != through
                || RequireAsOfString(root, "units") != "lin"
                || RequireAsOfString(root, "sort_order") != "asc"
                || RequireAsOfString(root, "order_by") != "observation_date"
                || RequireAsOfInt(root, "output_type") != 1)
                throw new InvalidDataException("FRED returned incompatible observation request metadata.");
            var count = RequireAsOfInt(root, "count");
            var returnedOffset = RequireAsOfInt(root, "offset");
            var returnedLimit = RequireAsOfInt(root, "limit");
            var rows = RequireAsOfArray(root, "observations");
            if (count < 0 || (total.HasValue && count != total.Value) || returnedOffset != offset
                || returnedLimit != pageSize || offset > count
                || rows.GetArrayLength() != Math.Min(pageSize, count - offset))
                throw new InvalidDataException("FRED returned incomplete or inconsistent pagination metadata.");
            total = count;
            foreach (var row in rows.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                var date = RequireAsOfDate(row, "date");
                if (date < from || date > through || date > asOf || (previous.HasValue && date <= previous.Value))
                    throw new InvalidDataException("FRED returned an out-of-range, repeated, or unordered observation date.");
                var start = RequireAsOfDate(row, "realtime_start");
                var end = RequireAsOfDate(row, "realtime_end");
                // A single-day snapshot must explicitly cover that date. Never substitute the request date.
                if (start > end || start > asOf || end < asOf)
                    throw new InvalidDataException("FRED observation vintage evidence does not cover the requested historical date.");
                var original = RequireAsOfString(row, "value");
                decimal? value = null;
                if (original != ".")
                {
                    // TryParse alone silently rounds values that exceed decimal precision.
                    var text = original.AsSpan();
                    var point = text.IndexOf('.');
                    var scale = point < 0 ? 0 : text[(point + 1)..].TrimEnd('0').Length;
                    if (!decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                            CultureInfo.InvariantCulture, out var parsed) || parsed.Scale < scale || text.Contains('\0'))
                        throw new InvalidDataException("FRED returned a malformed economic value.");
                    value = parsed;
                }
                observations.Add(new(date, start, end, original, value));
                previous = date;
            }
            pages.Add(AsOfEvidence(json));
            offset += rows.GetArrayLength();
            if (offset == count)
            {
                ct.ThrowIfCancellationRequested();
                return new(series, from, through, asOf, units, frequency, seasonal, clock.GetUtcNow(),
                    observations.AsReadOnly(), AsOfEvidence(metadataJson), pages.AsReadOnly());
            }
        }
        throw new InvalidDataException("FRED as-of acquisition exceeded its page budget; no partial dataset was admitted.");
    }

    private static JsonDocument ParseSnapshotJson(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Malformed or ambiguous FRED snapshot response.");
        }
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object && !root.TryGetProperty("error_code", out _)
            && !root.TryGetProperty("error_message", out _))
            return document;

        document.Dispose();
        throw new InvalidDataException("FRED did not return a successful snapshot response.");
    }

    private async Task<string> ReadAsOfResponseAsync(string url, string series, string operation, CancellationToken ct)
    {
        using var response = await ExecuteGetAsync(url, series, operation, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if ((int)response.StatusCode == 429)
            throw CreateRateLimitException("FRED as-of acquisition rate limit exceeded.", series,
                HttpResiliencePolicy.ExtractRetryAfter(response) ?? TimeSpan.FromSeconds(60), response);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"FRED as-of acquisition returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        if (response.StatusCode != System.Net.HttpStatusCode.OK || response.Content.Headers.Contains("Content-Range"))
            throw new InvalidDataException("FRED returned an incomplete HTTP response.");
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return json;
    }

    private static FredAsOfResponseEvidence AsOfEvidence(string json) => new(json, Sha256Digest.ComputeUtf8(json));
    private static string AsOfDateText(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static JsonElement RequireAsOfProperty(JsonElement element, string name, JsonValueKind kind)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Expected FRED response object.");
        // Reject ambiguous JSON rather than letting GetProperty silently choose the last value.
        var matches = element.EnumerateObject().Where(p => p.NameEquals(name)).ToArray();
        if (matches.Length != 1 || matches[0].Value.ValueKind != kind)
            throw new InvalidDataException($"FRED response lacks a unique valid {name} field.");
        return matches[0].Value;
    }

    private static JsonElement RequireAsOfArray(JsonElement element, string name)
        => RequireAsOfProperty(element, name, JsonValueKind.Array);

    private static string RequireAsOfString(JsonElement element, string name)
    {
        var value = RequireAsOfProperty(element, name, JsonValueKind.String).GetString();
        return !string.IsNullOrWhiteSpace(value) ? value : throw new InvalidDataException($"FRED {name} is empty.");
    }

    private static int RequireAsOfInt(JsonElement element, string name)
        => RequireAsOfProperty(element, name, JsonValueKind.Number).TryGetInt32(out var value)
            ? value : throw new InvalidDataException($"FRED {name} is not an integer.");

    private static DateOnly RequireAsOfDate(JsonElement element, string name)
        => DateOnly.TryParseExact(RequireAsOfString(element, name), "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var value) ? value : throw new InvalidDataException($"FRED {name} is not a valid date.");

    private static void RequireAsOfDay(JsonElement element, DateOnly date)
    {
        if (RequireAsOfDate(element, "realtime_start") != date || RequireAsOfDate(element, "realtime_end") != date)
            throw new InvalidDataException("FRED did not attest the requested single-day real-time period.");
    }
}
