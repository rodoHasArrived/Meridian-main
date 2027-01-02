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
using Meridian.Infrastructure.Utilities;
using Meridian.Contracts.SecurityMaster;
using Serilog;

namespace Meridian.Infrastructure.Adapters.Fred;

/// <summary>
/// Historical provider for FRED economic time series.
/// Legacy chart clients can request explicitly synthetic bars. Fixed-income consumers use
/// GetRateObservationsAsync, which preserves units and vintage evidence without OHLC conversion.
/// </summary>
[DataSource("fred", "FRED Economic Data", DataSourceType.Historical, DataSourceCategory.Free,
    Priority = 28, Description = "Federal Reserve Economic Data time series mapped to synthetic daily bars")]
[ImplementsAdr("ADR-001", "FRED historical provider implementation")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
[ImplementsAdr("ADR-005", "Attribute-based provider discovery")]
[RequiresCredential("FRED_API_KEY",
    EnvironmentVariables = new[] { "FRED_API_KEY", "FRED__APIKEY" },
    DisplayName = "API Key",
    Description = "FRED API key from https://fred.stlouisfed.org/docs/api/api_key.html")]
public sealed partial class FredHistoricalDataProvider : BaseHistoricalDataProvider, ISecurityRateObservationProvider
{
    private const string ApiBaseUrl = "https://api.stlouisfed.org/fred";
    private readonly string? _apiKey;

    public override string Name => "fred";
    public override string DisplayName => "FRED Economic Data";
    public override string Description => "Federal Reserve economic time series mapped to synthetic daily bars by series ID.";
    protected override string HttpClientName => HttpClientNames.FredHistorical;

    public override int Priority => 28;
    public override TimeSpan RateLimitDelay => TimeSpan.FromMilliseconds(500);
    public override int MaxRequestsPerWindow => 120;
    public override TimeSpan RateLimitWindow => TimeSpan.FromMinutes(1);

    public override HistoricalDataCapabilities Capabilities { get; } =
        HistoricalDataCapabilities.BarsOnly.WithMarkets("US");

    public FredHistoricalDataProvider(string? apiKey = null, HttpClient? httpClient = null, ILogger? log = null)
        : base(httpClient, log)
    {
        _apiKey = apiKey ?? Environment.GetEnvironmentVariable("FRED_API_KEY");
    }

    public override async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_apiKey))
            return false;

        try
        {
            using var response = await ExecuteGetAsync(
                $"{ApiBaseUrl}/series/observations?series_id=GDP&api_key={Uri.EscapeDataString(_apiKey)}&file_type=json&limit=1",
                "GDP", "availability", ct).ConfigureAwait(false);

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
        ThrowIfDisposed();
        ValidateSymbol(symbol);

        if (string.IsNullOrWhiteSpace(_apiKey))
            throw new InvalidOperationException("FRED API key is required. Set FRED_API_KEY environment variable.");

        var normalizedSeriesId = NormalizeSymbol(symbol);
        var url = BuildRequestUrl(normalizedSeriesId, from, to);

        Log.Information("Requesting FRED history for {SeriesId}", normalizedSeriesId);

        try
        {
            using var response = await ExecuteGetAsync(url, symbol, "history", ct).ConfigureAwait(false);
            var httpResult = await HandleHttpResponseAsync(response, normalizedSeriesId, "economic observations", ct).ConfigureAwait(false);

            if (httpResult.IsNotFound)
                return Array.Empty<HistoricalBar>();

            if (!httpResult.IsSuccess)
            {
                if (httpResult.IsRateLimited)
                {
                    throw CreateRateLimitException(
                        $"{Name} API rate limit exceeded for {normalizedSeriesId}",
                        normalizedSeriesId,
                        httpResult.RetryAfter ?? TimeSpan.FromSeconds(60),
                        response);
                }

                throw new InvalidOperationException($"Failed to fetch FRED data for {normalizedSeriesId}: {httpResult.ErrorMessage}");
            }

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var payload = DeserializeResponse<FredObservationsResponse>(json, normalizedSeriesId);

            if (payload?.Observations is null || payload.Observations.Count == 0)
                return Array.Empty<HistoricalBar>();

            return payload.Observations
                .Select(o => TryMapObservation(normalizedSeriesId, o, from, to))
                .Where(static b => b is not null)
                .Select(static b => b!)
                .OrderBy(b => b.SessionDate)
                .ToList();
        }
        catch (JsonException ex)
        {
            Log.Error(ex, "Failed to parse FRED response for {SeriesId}", normalizedSeriesId);
            throw new InvalidOperationException($"Failed to parse FRED data for {normalizedSeriesId}", ex);
        }
    }

    protected override string NormalizeSymbol(string symbol)
        => symbol.Trim().ToUpperInvariant();

    internal TimeProvider RateClock { get; init; } = TimeProvider.System;

    private DateOnly CurrentFredDay => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(
        RateClock.GetUtcNow(), TimeZoneInfo.FindSystemTimeZoneById("America/Chicago")).DateTime);

    /// <summary>Dedicated rate/fixing ingress. FRED's realtime dates are vintages, never fabricated publication timestamps.</summary>
    public async Task<IReadOnlyList<SecurityRateObservationDto>> GetRateObservationsAsync(
        string seriesId, DateOnly? from, DateOnly? to, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ValidateSymbol(seriesId);
        if (string.IsNullOrWhiteSpace(_apiKey))
            throw new InvalidOperationException("FRED API key is required. Configure the connection before loading rate observations.");
        ct.ThrowIfCancellationRequested();
        var start = from ?? FredEarliestRealtimeDate;
        var end = to ?? DateOnly.MaxValue;
        if (start < FredEarliestRealtimeDate || end < start)
            throw new ArgumentException("FRED rate observation dates must be ordered and within the provider range.");

        var normalized = NormalizeSymbol(seriesId);
        var metadata = await ReadSeriesDayAsync(normalized, CurrentFredDay, ct).ConfigureAwait(false);
        var unit = NativeRateUnit(metadata.Units);
        var kind = RateKind(normalized);
        ValidateBenchmark(metadata, kind);

        var snapshot = await ReadSnapshotAsync(metadata, start, end, 100000, AsOfMaxPages, RateClock, ct)
            .ConfigureAwait(false);
        var rates = new List<SecurityRateObservationDto>();
        foreach (var row in snapshot.Observations)
        {
            ct.ThrowIfCancellationRequested();
            if (row.Value is not { } value)
                continue; // Only FRED's explicit "." marker maps to null.
            if (kind != SecurityRateObservationKind.EconomicObservation && row.RealtimeStart < row.ObservationDate)
                throw new InvalidDataException("FRED benchmark vintage predates the observation.");
            rates.Add(new(Name, normalized, value, row.OriginalValue, unit, metadata.Units, row.ObservationDate,
                PublishedAt: null, row.RealtimeStart, row.RealtimeEnd, snapshot.RetrievedAt,
                "lin (untransformed provider level)", kind,
                Currency: kind == SecurityRateObservationKind.EconomicObservation ? null : "USD"));
        }
        ct.ThrowIfCancellationRequested();
        return rates;
    }

    private static void ValidateBenchmark(SeriesDay metadata, SecurityRateObservationKind kind)
    {
        if (kind == SecurityRateObservationKind.EconomicObservation)
            return;

        var frequency = metadata.Series switch
        {
            "DFF" => "Daily, 7-Day",
            _ when metadata.Series.StartsWith("GS", StringComparison.Ordinal) => "Monthly",
            _ => "Daily"
        };
        if (metadata.Units != "Percent" || metadata.Frequency != frequency ||
            metadata.SeasonalAdjustment != "Not Seasonally Adjusted")
            throw new InvalidDataException("FRED benchmark units, frequency or seasonal adjustment conflict with the series.");
    }

    private static SecurityRateUnit NativeRateUnit(string units) => units switch
    {
        "Percent" => SecurityRateUnit.Percent,
        "Basis Points" => SecurityRateUnit.BasisPoints,
        "Annual Fraction" => SecurityRateUnit.Fraction,
        "Index" => SecurityRateUnit.IndexLevel,
        _ when units.StartsWith("Index ", StringComparison.Ordinal) => SecurityRateUnit.IndexLevel,
        _ => throw new InvalidOperationException("FRED units are not a supported rate or index convention.")
    };

    // A shared prefix does not establish a Treasury instrument or a USD fixing.
    private static SecurityRateObservationKind RateKind(string series) => series switch
    {
        "DGS1MO" or "DGS3MO" or "DGS6MO"
            or "DGS1" or "DGS2" or "DGS3" or "DGS5" or "DGS7" or "DGS10" or "DGS20" or "DGS30"
            or "GS1M" or "GS3M" or "GS6M" or "GS1" or "GS2" or "GS3" or "GS5" or "GS7" or "GS10" or "GS20" or "GS30"
            => SecurityRateObservationKind.TreasuryConstantMaturityYield,
        "SOFR" or "EFFR" or "DFF" or "OBFR" or "SOFR30DAYAVG" or "SOFR90DAYAVG" or "SOFR180DAYAVG"
            => SecurityRateObservationKind.ObservedFixing,
        _ => SecurityRateObservationKind.EconomicObservation
    };

    private string BuildRequestUrl(string seriesId, DateOnly? from, DateOnly? to)
    {
        var query = new List<string>
        {
            $"series_id={Uri.EscapeDataString(seriesId)}",
            $"api_key={Uri.EscapeDataString(_apiKey!)}",
            "file_type=json",
            "sort_order=asc"
        };

        if (from.HasValue)
            query.Add($"observation_start={AsOfDateText(from.Value)}");
        if (to.HasValue)
            query.Add($"observation_end={AsOfDateText(to.Value)}");

        return $"{ApiBaseUrl}/series/observations?{string.Join("&", query)}";
    }

    private HistoricalBar? TryMapObservation(string seriesId, FredObservation observation, DateOnly? from, DateOnly? to)
    {
        if (!ProviderDateParsing.TryParseProviderDate(observation.Date, "yyyy-MM-dd", out var sessionDate))
            return null;

        if (from.HasValue && sessionDate < from.Value)
            return null;
        if (to.HasValue && sessionDate > to.Value)
            return null;

        if (string.IsNullOrWhiteSpace(observation.Value) || observation.Value == ".")
            return null;

        if (!decimal.TryParse(observation.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            return null;

        return new HistoricalBar(
            Symbol: seriesId,
            SessionDate: sessionDate,
            Open: value,
            High: value,
            Low: value,
            Close: value,
            Volume: 0,
            Source: Name,
            SequenceNumber: sessionDate.DayNumber,
            // Economic observations are not evidence of raw exchange prices.
            PriceBasis: HistoricalPriceBasis.Unknown)
        { VolumeStatus = VolumeAvailability.NotApplicable };
    }

    private sealed class FredObservationsResponse
    {
        [JsonPropertyName("observations")]
        public List<FredObservation>? Observations { get; set; }
    }

    private sealed class FredObservation
    {
        [JsonPropertyName("date")]
        public string? Date { get; set; }

        [JsonPropertyName("value")]
        public string? Value { get; set; }
    }
}
