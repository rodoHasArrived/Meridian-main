using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.ProviderSdk.Declarative;

namespace Meridian.Infrastructure.Adapters.Declarative;

/// <summary>What one interest-rate fixing request admitted.</summary>
/// <param name="Observations">Admitted fixings, oldest first.</param>
/// <param name="UnfixedDates">Rows whose rate was an explicit null: dates the publisher did not fix.</param>
/// <param name="ResponseSha256">Digest of the response body the fixings were read from.</param>
public sealed record DeclarativeRateFixingBatch(
    IReadOnlyList<SecurityRateObservationDto> Observations, int UnfixedDates, string ResponseSha256);

/// <summary>
/// The interest-rate fixing capability of a declarative provider instance. It shares the instance's
/// credential, host confinement, request budget and concurrency gate.
/// </summary>
/// <remarks>
/// Admission is all-or-nothing: a response with an unreadable date, a rate that is not a number, two
/// different rates for one date or a row for another series yields no fixing at all. An explicit
/// null is a date the publisher did not fix; it is counted and never becomes zero or is filled from
/// another date. A rate may be negative: several published overnight rates have been.
/// </remarks>
public sealed partial class DeclarativeHistoricalDataProvider
{
    private const string UnchangedRateTransformation = "none (publisher value as published)";

    /// <summary>
    /// Fixings of one declared series in the inclusive window, in the declared unit and currency.
    /// Every fixing cites the instance revision it was read under, and that revision is retained
    /// before anything is returned.
    /// </summary>
    /// <exception cref="ArgumentException">The series is not declared or the window cannot be requested.</exception>
    /// <exception cref="InvalidDataException">The response could not be admitted. Nothing was accepted.</exception>
    /// <exception cref="InvalidOperationException">The credential was refused, or evidence could not be retained.</exception>
    public async Task<DeclarativeRateFixingBatch> GetRateFixingsAsync(
        string seriesId, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        var spec = _spec.RateFixings ?? throw new NotSupportedException($"{Name} does not declare interest-rate fixings.");
        if (string.IsNullOrWhiteSpace(seriesId) || !spec.Series.TryGetValue(seriesId.Trim(), out var series))
            throw new ArgumentException(
                $"{Name} declares no series named '{seriesId}'. Declared series: {string.Join(", ", spec.Series.Keys.Order(StringComparer.Ordinal))}.");
        if (from == default || to < from)
            throw new ArgumentException("A reference rate request needs a start date on or before its end date.");
        if (to.DayNumber - from.DayNumber > spec.MaxWindowDays)
            throw new ArgumentException($"Request at most {spec.MaxWindowDays} days of reference rates from {Name} at a time.");

        DeclarativeRateFixingBatch batch;
        try
        {
            var url = BuildUrl(AsSeriesTemplate(spec.PathTemplate),
                spec.QueryTemplate.Select(static q => KeyValuePair.Create(q.Key, AsSeriesTemplate(q.Value))).ToArray(),
                spec.RequestDateFormat, null, series.Code, from, to, null);
            var body = await FetchPageAsync(url, series.SeriesId, "declarative-rate-fixings", ct).ConfigureAwait(false);
            if (body.Length > MaxAcquisitionBytes)
                throw RefusedFixings("the response exceeds the acquisition size limit");
            batch = AdmitRateFixings(spec, series, body, from, to);
        }
        catch (Exception ex) when (TranslateFixingFailure(ex, ct) is { } translated)
        {
            Log.Warning("Declarative provider {Provider} interest-rate fixing request failed ({Failure})", Name, translated.GetType().Name);
            throw translated;
        }

        // The fixings cite this revision, and an operator may record a contractual fixing from them.
        if (_evidence is not null && !await _evidence.RetainRevisionAsync(Log).ConfigureAwait(false))
            throw new InvalidOperationException($"{Name} could not retain the configuration revision its fixings cite, so nothing was returned.");
        return batch;
    }

    /// <summary>The series placeholder is filled by the shared URL builder, so encoding and host confinement stay in one place.</summary>
    private static string AsSeriesTemplate(string template) => template.Replace("{{series}}", "{{symbol}}", StringComparison.Ordinal);

    private DeclarativeRateFixingBatch AdmitRateFixings(
        DeclarativeRateFixingsSpec spec, DeclarativeRateSeriesSpec series, byte[] body, DateOnly from, DateOnly to)
    {
        JsonDocument document;
        try
        {
            StrictUtf8.GetCharCount(body);
            document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (Exception ex) when (ex is DecoderFallbackException or JsonException)
        {
            throw RefusedFixings("it is not valid JSON");
        }

        using (document)
        {
            if (!spec.RowsPath.TryRead(document.RootElement, out var rows) || rows.ValueKind != JsonValueKind.Array)
                throw RefusedFixings($"it has no array at '{spec.RowsPath}'");
            if (rows.GetArrayLength() > MaxAcquisitionRows)
                throw RefusedFixings("it exceeds the acquisition row limit");

            var (unit, sourceUnits) = series.Unit switch
            {
                DeclarativeRateUnit.Fraction => (SecurityRateUnit.Fraction, "Fraction"),
                DeclarativeRateUnit.BasisPoints => (SecurityRateUnit.BasisPoints, "Basis points"),
                _ => (SecurityRateUnit.Percent, "Percent")
            };
            // Deterministic, so a fixing read again for the same date is recognisably the same evidence.
            var transformation = $"{UnchangedRateTransformation}; {Name}@{_provenance.InstanceRevision}";
            var retrievedAt = _clock.GetUtcNow();
            var admitted = new Dictionary<DateOnly, SecurityRateObservationDto>();
            var unfixed = new HashSet<DateOnly>();
            foreach (var row in rows.EnumerateArray())
            {
                if (!DateOnly.TryParseExact(ReadText(row, spec.DateField), spec.DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    throw RefusedFixings($"a row has no date in the declared format {spec.DateFormat}");
                if (spec.SeriesField is not null &&
                    !string.Equals(ReadText(row, spec.SeriesField)?.Trim(), series.Code, StringComparison.OrdinalIgnoreCase))
                    throw RefusedFixings($"it holds a row that is not {series.Code}, the series requested");
                if (date < from || date > to)
                    continue;
                // One day of allowance covers a publisher whose local date is ahead of UTC.
                if (date.DayNumber > DateOnly.FromDateTime(retrievedAt.UtcDateTime).DayNumber + 1)
                    throw RefusedFixings($"it dates a {series.SeriesId} rate {date:yyyy-MM-dd}, in the future; a fixing is a rate already set");
                if (!spec.ValueField.TryRead(row, out var value))
                    throw RefusedFixings("a row has no rate at the mapped field");
                if (value.ValueKind == JsonValueKind.Null)
                {
                    unfixed.Add(date);
                    continue;
                }

                var original = value.ValueKind switch
                {
                    JsonValueKind.Number => value.GetRawText(),
                    JsonValueKind.String => value.GetString()!.Trim(),
                    _ => string.Empty
                };
                if (!decimal.TryParse(original, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                        CultureInfo.InvariantCulture, out var published))
                    throw RefusedFixings($"the {series.SeriesId} rate for {date:yyyy-MM-dd} is not a number");

                if (admitted.TryGetValue(date, out var existing))
                {
                    if (existing.Value != published)
                        throw RefusedFixings($"it states two {series.SeriesId} rates for {date:yyyy-MM-dd}");
                    continue;
                }

                admitted.Add(date, new SecurityRateObservationDto(
                    Name, series.SeriesId, published, original, unit, sourceUnits, date,
                    PublishedAt: null, VintageDate: null, VintageEndDate: null, retrievedAt,
                    transformation, SecurityRateObservationKind.ObservedFixing, series.Currency));
            }

            // A date stated once as a rate and once as "not fixed" is a contradiction, not a fixing.
            if (unfixed.FirstOrDefault(admitted.ContainsKey) is { } contradicted && contradicted != default)
                throw RefusedFixings($"it states {series.SeriesId} for {contradicted:yyyy-MM-dd} both as a rate and as not fixed");
            return new(admitted.Values.OrderBy(static o => o.ObservationDate).ToArray(), unfixed.Count, Sha256Digest.Compute(body));
        }
    }
}
