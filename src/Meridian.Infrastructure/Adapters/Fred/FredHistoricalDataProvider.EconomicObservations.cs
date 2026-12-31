using System.Text.Json;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Infrastructure.Adapters.Fred;

/// <summary>A reviewed mapping from a FRED series to an exact contractual index and explicit source units.</summary>
public sealed record FredEconomicSeriesDefinition(string SeriesId, string IndexName,
    BondMarketObservationKind Kind, BondMarketValueUnit Unit, string SourceName, string? Currency = null);

/// <summary>Unmodified response evidence is available to the host's evidence retainer; missing observations stay explicit.</summary>
public sealed record FredEconomicObservationsResult(
    IReadOnlyList<BondMarketObservationInput> Observations,
    IReadOnlyList<DateOnly> MissingDates,
    string RawResponseJson,
    string ResponseSha256)
{
    public FredAsOfResponseEvidence? Metadata { get; init; }
}

public sealed partial class FredHistoricalDataProvider
{
    /// <summary>
    /// Fetches typed, vintage-bound index observations independently of synthetic OHLC bars.
    /// Series mapping is explicit: benchmark yields are never turned into discount factors.
    /// FRED's vintage date is retained as a date, not invented as a publication-time instant.
    /// </summary>
    public async Task<FredEconomicObservationsResult> GetEconomicObservationsAsync(
        FredEconomicSeriesDefinition definition, DateOnly from, DateOnly to, DateOnly vintageDate, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(definition);
        ct.ThrowIfCancellationRequested();
        if (from < FredEarliestRealtimeDate || to < from || vintageDate > CurrentFredDay || to > vintageDate
            || string.IsNullOrWhiteSpace(definition.SeriesId) || string.IsNullOrWhiteSpace(definition.IndexName)
            || string.IsNullOrWhiteSpace(definition.SourceName)
            || definition.Kind is not (BondMarketObservationKind.Fixing or BondMarketObservationKind.InflationIndex)
            || definition.Kind == BondMarketObservationKind.Fixing && definition.Unit is not (BondMarketValueUnit.Percent or BondMarketValueUnit.AnnualFraction)
            || definition.Kind == BondMarketObservationKind.InflationIndex && definition.Unit != BondMarketValueUnit.IndexLevel)
            throw new ArgumentException("A typed economic request needs a declared series, index, source, date window, vintage and rate/index units.");
        if (string.IsNullOrWhiteSpace(_apiKey))
            throw new InvalidOperationException("FRED API key is required. Set FRED_API_KEY environment variable.");
        var series = NormalizeSymbol(definition.SeriesId);
        var kind = RateKind(series);
        if (kind == SecurityRateObservationKind.TreasuryConstantMaturityYield ||
            (kind == SecurityRateObservationKind.ObservedFixing &&
             (definition.Kind != BondMarketObservationKind.Fixing || definition.Unit != BondMarketValueUnit.Percent ||
              (definition.Currency is not null && !string.Equals(definition.Currency, "USD", StringComparison.OrdinalIgnoreCase)))))
            throw new ArgumentException("The reviewed binding conflicts with the FRED benchmark convention.");

        var metadata = await ReadSeriesDayAsync(series, vintageDate, ct).ConfigureAwait(false);
        ValidateBenchmark(metadata, kind);
        var expected = definition.Unit switch
        {
            BondMarketValueUnit.Percent => SecurityRateUnit.Percent,
            BondMarketValueUnit.AnnualFraction => SecurityRateUnit.Fraction,
            BondMarketValueUnit.IndexLevel => SecurityRateUnit.IndexLevel,
            _ => throw new ArgumentException("Unsupported FRED binding units.")
        };
        if (NativeRateUnit(metadata.Units) != expected)
            throw new InvalidDataException("FRED native units conflict with the reviewed binding.");

        // The intake receipt proves one original response. Never splice or reserialize multiple pages.
        var snapshot = await ReadSnapshotAsync(metadata, from, to, 100000, 1, RateClock, ct).ConfigureAwait(false);
        var observations = new List<BondMarketObservationInput>();
        var missing = new List<DateOnly>();
        foreach (var row in snapshot.Observations)
        {
            ct.ThrowIfCancellationRequested();
            if (row.Value is not { } value)
            {
                missing.Add(row.ObservationDate);
                continue;
            }

            if (definition.Kind == BondMarketObservationKind.Fixing && row.RealtimeStart < row.ObservationDate)
                throw new InvalidDataException("FRED fixing vintage predates the observation.");
            var date = AsOfDateText(row.ObservationDate);
            var vintage = AsOfDateText(row.RealtimeStart);
            // Keep the existing row evidence stable across overlapping requests and receipt replay.
            var sourceFacts = JsonSerializer.Serialize(new[] { series, date, row.OriginalValue, vintage });
            observations.Add(BondMarketDataRules.Normalize(new BondMarketObservationInput(
                $"{series}:{date}", row.RealtimeStart.DayNumber + 1L, definition.Kind, Name, definition.IndexName,
                row.ObservationDate, definition.Unit, value, definition.SourceName, Sha256Digest.ComputeUtf8(sourceFacts),
                $"https://fred.stlouisfed.org/series/{Uri.EscapeDataString(series)}?observation_date={date}&vintage_date={vintage}",
                Currency: definition.Currency, SourceVintageDate: row.RealtimeStart)));
        }
        ct.ThrowIfCancellationRequested();
        var page = snapshot.Pages.Single();
        return new(observations.AsReadOnly(), missing.AsReadOnly(), page.RawJson, page.Sha256)
        { Metadata = snapshot.Metadata };
    }
}
