using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.ReferenceRates;

namespace Meridian.Infrastructure.Adapters.Fred;

public sealed partial class FredHistoricalDataProvider
{
    private static readonly DateOnly FredEarliestRealtimeDate = new(1776, 7, 4);
    private const int FredMaximumSelectedDates = 32;
    private const int FredMaximumDatasetRows = 250000;
    private const long FredMaximumEvidenceCharacters = 8_000_000;

    /// <summary>Acquires all requested native-level real-time windows or fails without returning a partial dataset.
    /// For selected dates use separate output_type=1 windows, preserving exact date-specific metadata.
    /// </summary>
    public async Task<FredEconomicDataset> GetEconomicDatasetAsync(FredEconomicDatasetRequest request,
        TimeProvider? timeProvider = null, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        ValidateSymbol(request.SeriesId);
        ct.ThrowIfCancellationRequested();
        var clock = timeProvider ?? TimeProvider.System;
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        if (!Enum.IsDefined(request.Mode) || request.From < FredEarliestRealtimeDate || request.Through < request.From
            || request.Through > today || request.PageSize is < 1 or > 100000)
            throw new ArgumentException("A valid historical observation window, mode and page size are required.");
        if (request.Units != "lin" || request.Frequency is not null || request.AggregationMethod is not null)
            throw new NotSupportedException("Only native levels and frequency are admitted. FRED transformations and aggregation require separate historical validation.");
        if (string.IsNullOrWhiteSpace(_apiKey))
            throw new InvalidOperationException("FRED API key is required.");
        var series = NormalizeSymbol(request.SeriesId);
        var selected = request.VintageDates?.Order().ToArray();
        request = request with { SeriesId = series, VintageDates = selected };
        var windows = EconomicWindows(request, today);
        var slices = new List<FredEconomicDatasetSlice>(windows.Count);
        var rows = 0;
        long evidence = 0;
        foreach (var (start, end, outputType) in windows)
        {
            ct.ThrowIfCancellationRequested();
            var slice = await ReadEconomicWindowAsync(request, start, end, outputType,
                FredMaximumDatasetRows - rows, FredMaximumEvidenceCharacters - evidence, ct).ConfigureAwait(false);
            rows += slice.Observations.Count;
            evidence += slice.Metadata.RawJson.Length + slice.Pages.Sum(page => (long)page.RawJson.Length);
            slices.Add(slice);
        }
        ct.ThrowIfCancellationRequested();
        return new(request, clock.GetUtcNow(), slices.AsReadOnly());
    }

    private static IReadOnlyList<(DateOnly Start, DateOnly End, int OutputType)> EconomicWindows(
        FredEconomicDatasetRequest request, DateOnly today)
    {
        if (request.Mode == FredEconomicAcquisitionMode.LatestAvailable)
        {
            if (request.AsOf.HasValue || request.VintageStart.HasValue || request.VintageDates is not null)
                throw new ArgumentException("Latest acquisition cannot specify historical vintage parameters.");
            return [(today, today, 1)];
        }
        if (request.Mode == FredEconomicAcquisitionMode.SelectedVintageDates)
        {
            if (request.AsOf.HasValue || request.VintageStart.HasValue || request.VintageDates is not { Count: > 0 and <= FredMaximumSelectedDates } dates
                || dates.Distinct().Count() != dates.Count || dates.Any(date => date < FredEarliestRealtimeDate || date >= today))
                throw new ArgumentException("Provide distinct, completed selected vintage dates (maximum 32), without other vintage parameters.");
            return dates.Select(date => (date, date, 1)).ToArray();
        }
        if (request.VintageDates is not null || request.AsOf is not { } end || end < FredEarliestRealtimeDate || end >= today)
            throw new ArgumentException("A completed historical information cutoff is required.");
        if (request.Mode == FredEconomicAcquisitionMode.RevisionHistory)
        {
            if (request.VintageStart is not { } start || start < FredEarliestRealtimeDate || start > end)
                throw new ArgumentException("Revision history needs an explicit vintage start through the cutoff.");
            return [(start, end, 1)];
        }
        if (request.VintageStart.HasValue)
            throw new ArgumentException("VintageStart is only supported for bounded revision history.");
        return request.Mode switch
        {
            FredEconomicAcquisitionMode.HistoricalAsOf => [(end, end, 1)],
            FredEconomicAcquisitionMode.InitialRelease => [(FredEarliestRealtimeDate, end, 4)],
            FredEconomicAcquisitionMode.AllVintages => [(FredEarliestRealtimeDate, end, 1)],
            _ => throw new NotSupportedException("Unsupported FRED acquisition mode.")
        };
    }

    private async Task<FredEconomicDatasetSlice> ReadEconomicWindowAsync(FredEconomicDatasetRequest request,
        DateOnly start, DateOnly end, int outputType, int remainingRows, long remainingEvidence, CancellationToken ct)
    {
        var series = request.SeriesId;
        var realTime = $"&realtime_start={AsOfDateText(start)}&realtime_end={AsOfDateText(end)}";
        var metadataUrl = $"{ApiBaseUrl}/series?series_id={Uri.EscapeDataString(series)}"
            + $"&api_key={Uri.EscapeDataString(_apiKey!)}&file_type=json" + realTime;
        var metadataJson = await ReadAsOfResponseAsync(metadataUrl, series, "economic history metadata", ct).ConfigureAwait(false);
        remainingEvidence -= metadataJson.Length;
        if (remainingEvidence < 0)
            throw new InvalidDataException("FRED dataset exceeds the evidence budget.");
        using var metadataDoc = JsonDocument.Parse(metadataJson);
        var root = metadataDoc.RootElement;
        RequireWindow(root, start, end);
        var definitions = RequireAsOfArray(root, "seriess").EnumerateArray().ToArray();
        if (definitions.Length == 0)
            throw new InvalidDataException("FRED returned no historical series metadata.");
        var metadata = definitions.Select(definition =>
        {
            if (RequireAsOfString(definition, "id") != series)
                throw new InvalidDataException("FRED returned a different series identity.");
            var validFrom = RequireAsOfDate(definition, "realtime_start");
            var validTo = RequireAsOfDate(definition, "realtime_end");
            if (validFrom < start || validTo > end || validFrom > validTo)
                throw new InvalidDataException("FRED series metadata has an invalid real-time interval.");
            return (From: validFrom, To: validTo, Units: RequireAsOfString(definition, "units"),
                Frequency: RequireAsOfString(definition, "frequency"), Seasonal: RequireAsOfString(definition, "seasonal_adjustment"));
        }).OrderBy(definition => definition.From).ToArray();
        var native = metadata[0];
        if (metadata.Any(definition => definition.Units != native.Units || definition.Frequency != native.Frequency
            || definition.Seasonal != native.Seasonal))
            throw new NotSupportedException("Historical units, frequency or seasonal adjustment changed. Acquire narrower compatible windows.");
        for (var i = 1; i < metadata.Length; i++)
            if (metadata[i - 1].To >= metadata[i].From)
                throw new InvalidDataException("FRED returned overlapping metadata revisions.");

        var observations = new List<FredEconomicRevision>();
        var pages = new List<FredEconomicEvidence>();
        int? total = null;
        var offset = 0;
        DateOnly? previousDate = null;
        var url = BuildRequestUrl(series, request.From, request.Through) + realTime
            + $"&output_type={outputType.ToString(CultureInfo.InvariantCulture)}&units=lin";
        for (var page = 0; page < AsOfMaxPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            var json = await ReadAsOfResponseAsync(url + $"&limit={request.PageSize.ToString(CultureInfo.InvariantCulture)}"
                + $"&offset={offset.ToString(CultureInfo.InvariantCulture)}", series, "economic history observations", ct).ConfigureAwait(false);
            remainingEvidence -= json.Length;
            if (remainingEvidence < 0)
                throw new InvalidDataException("FRED dataset exceeds the evidence budget.");
            using var document = JsonDocument.Parse(json);
            var payload = document.RootElement;
            RequireWindow(payload, start, end);
            if (RequireAsOfDate(payload, "observation_start") != request.From || RequireAsOfDate(payload, "observation_end") != request.Through
                || RequireAsOfString(payload, "units") != "lin" || RequireAsOfString(payload, "order_by") != "observation_date"
                || RequireAsOfString(payload, "sort_order") != "asc" || RequireAsOfInt(payload, "output_type") != outputType)
                throw new InvalidDataException("FRED returned incompatible economic request metadata.");
            var count = RequireAsOfInt(payload, "count");
            var pageRows = RequireAsOfArray(payload, "observations");
            if (count < 0 || count > remainingRows || (total.HasValue && total.Value != count)
                || RequireAsOfInt(payload, "offset") != offset || RequireAsOfInt(payload, "limit") != request.PageSize
                || offset > count || pageRows.GetArrayLength() != Math.Min(request.PageSize, count - offset))
                throw new InvalidDataException("FRED returned an incomplete, excessive or inconsistent population.");
            total = count;
            foreach (var row in pageRows.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                var date = RequireAsOfDate(row, "date");
                var validFrom = RequireAsOfDate(row, "realtime_start");
                var validTo = RequireAsOfDate(row, "realtime_end");
                if (date < request.From || date > request.Through || date > validFrom || validFrom < start || validTo > end || validFrom > validTo
                    || (previousDate.HasValue && date < previousDate.Value))
                    throw new InvalidDataException("FRED economic observation date or real-time interval is inconsistent.");
                // A row's unit semantics must be supported throughout its vintage interval.
                var covered = validFrom;
                var complete = false;
                foreach (var definition in metadata)
                {
                    if (definition.To < covered)
                        continue;
                    if (definition.From > covered)
                        break;
                    if (definition.To >= validTo)
                    { complete = true; break; }
                    covered = definition.To.AddDays(1);
                }
                if (!complete)
                    throw new InvalidDataException("No continuous historical series metadata covers the returned observation.");
                var original = RequireAsOfString(row, "value");
                decimal? value = null;
                if (original != ".")
                {
                    if (!decimal.TryParse(original, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                        throw new InvalidDataException("FRED returned a malformed economic value.");
                    value = parsed;
                }
                observations.Add(new(date, validFrom, validTo, original, value));
                previousDate = date;
            }
            pages.Add(new(json, AsOfEvidence(json).Sha256));
            offset += pageRows.GetArrayLength();
            if (offset != count)
                continue;
            var ordered = observations.OrderBy(row => row.ObservationDate).ThenBy(row => row.RealtimeStart).ToArray();
            for (var i = 1; i < ordered.Length; i++)
                if (ordered[i - 1].ObservationDate == ordered[i].ObservationDate
                    && (outputType == 4 || ordered[i - 1].RealtimeEnd >= ordered[i].RealtimeStart))
                    throw new InvalidDataException("FRED returned duplicate or conflicting observation revisions.");
            ct.ThrowIfCancellationRequested();
            return new(start, end, outputType, native.Units, native.Frequency, native.Seasonal,
                Array.AsReadOnly(ordered), new(metadataJson, AsOfEvidence(metadataJson).Sha256), pages.AsReadOnly());
        }
        throw new InvalidDataException("FRED economic history exceeded its page budget; no partial dataset was admitted.");
    }

    private static void RequireWindow(JsonElement root, DateOnly start, DateOnly end)
    {
        if (RequireAsOfDate(root, "realtime_start") != start || RequireAsOfDate(root, "realtime_end") != end)
            throw new InvalidDataException("FRED did not attest the requested real-time window.");
    }
}
