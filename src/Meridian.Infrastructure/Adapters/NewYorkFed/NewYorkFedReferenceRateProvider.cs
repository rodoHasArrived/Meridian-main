using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.ReferenceRates;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Infrastructure.Adapters.NewYorkFed;

/// <summary>
/// Reads the Federal Reserve Bank of New York's published reference rates (SOFR, BGCR, TGCR, EFFR,
/// OBFR and the SOFR averages) as typed observations. The New York Fed is the administrator of these
/// rates and its markets data API needs no credential, so this source offers one capability only:
/// dated rate fixings in the publisher's own units.
/// </summary>
/// <remarks>
/// A date the publisher did not fix (a weekend or a US government securities market holiday) is
/// absent from the result and is never filled from a neighbouring date. The API does not state a
/// publication instant, so <see cref="SecurityRateObservationDto.PublishedAt"/> stays unknown.
/// </remarks>
public sealed class NewYorkFedReferenceRateProvider : ISecurityRateObservationProvider, IReferenceRateSourceDescriptor
{
    public const string ProviderName = "nyfed";
    public const string HttpClientName = "nyfed-reference-rates";
    public const string BaseAddress = "https://markets.newyorkfed.org/api/rates/";

    /// <summary>Longest window one request may cover; the review screens page by month or quarter.</summary>
    public const int MaxWindowDays = 366;

    private const string UnchangedTransformation = "none (publisher value as published)";

    private static readonly IReadOnlyDictionary<string, SeriesRoute> Routes = new Dictionary<string, SeriesRoute>(StringComparer.OrdinalIgnoreCase)
    {
        ["SOFR"] = new("secured/sofr", "SOFR", "percentRate", SecurityRateUnit.Percent, "Secured Overnight Financing Rate"),
        ["BGCR"] = new("secured/bgcr", "BGCR", "percentRate", SecurityRateUnit.Percent, "Broad General Collateral Rate"),
        ["TGCR"] = new("secured/tgcr", "TGCR", "percentRate", SecurityRateUnit.Percent, "Tri-Party General Collateral Rate"),
        ["EFFR"] = new("unsecured/effr", "EFFR", "percentRate", SecurityRateUnit.Percent, "Effective Federal Funds Rate"),
        ["OBFR"] = new("unsecured/obfr", "OBFR", "percentRate", SecurityRateUnit.Percent, "Overnight Bank Funding Rate"),
        ["SOFR30DAYAVG"] = new("secured/sofrai", "SOFRAI", "average30day", SecurityRateUnit.Percent, "30-day average SOFR"),
        ["SOFR90DAYAVG"] = new("secured/sofrai", "SOFRAI", "average90day", SecurityRateUnit.Percent, "90-day average SOFR"),
        ["SOFR180DAYAVG"] = new("secured/sofrai", "SOFRAI", "average180day", SecurityRateUnit.Percent, "180-day average SOFR"),
    };

    private readonly HttpClient _http;
    private readonly TimeProvider _clock;

    public NewYorkFedReferenceRateProvider(HttpClient httpClient, TimeProvider? clock = null)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _clock = clock ?? TimeProvider.System;
    }

    public string Name => ProviderName;

    public string DisplayName => "Federal Reserve Bank of New York reference rates";

    public bool RequiresCredential => false;

    public IReadOnlyList<ReferenceRateSeriesDto> Series { get; } = Routes
        .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
        .Select(static pair => new ReferenceRateSeriesDto(pair.Key, pair.Value.Description, "Percent", "USD"))
        .ToArray();

    public string Notes =>
        "Publisher of record for these rates. Each rate is dated by the day it applies to and is published the next business day. "
        + "Dates the publisher did not fix are absent, not carried forward.";

    public async Task<IReadOnlyList<SecurityRateObservationDto>> GetRateObservationsAsync(
        string seriesId, DateOnly? from, DateOnly? to, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(seriesId) || !Routes.TryGetValue(seriesId.Trim(), out var route))
            throw new ArgumentException(
                $"The New York Fed source does not publish a series named '{seriesId}'. Supported series: {string.Join(", ", Routes.Keys.Order(StringComparer.Ordinal))}.");
        var series = seriesId.Trim().ToUpperInvariant();
        return await ReadSeriesAsync(series, route, from, to, ct).ConfigureAwait(false);
    }

    /// <summary>Reads levels of the SOFR Index for period comparisons. Levels are never offered as rate fixings.</summary>
    public Task<IReadOnlyList<SecurityRateObservationDto>> GetSofrIndexLevelsAsync(
        DateOnly from, DateOnly to, CancellationToken ct = default)
        => ReadSeriesAsync("SOFRINDEX",
            new SeriesRoute("secured/sofrai", "SOFRAI", "index", SecurityRateUnit.IndexLevel, "SOFR Index"), from, to, ct);

    private async Task<IReadOnlyList<SecurityRateObservationDto>> ReadSeriesAsync(
        string series, SeriesRoute route, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
        var end = to ?? today;
        var start = from ?? end.AddDays(-31);
        if (start > end)
            throw new ArgumentException("The observation window starts after it ends.");
        if (end.DayNumber - start.DayNumber > MaxWindowDays)
            throw new ArgumentException($"Request at most {MaxWindowDays} days of reference rates at a time.");

        var url = string.Create(CultureInfo.InvariantCulture,
            $"{route.Path}/search.json?startDate={start:yyyy-MM-dd}&endDate={end:yyyy-MM-dd}");
        using var response = await _http.GetAsync(new Uri(new Uri(BaseAddress), url), ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"The New York Fed reference rate service returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var retrievedAt = _clock.GetUtcNow();

        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("refRates", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new JsonException("The New York Fed response did not contain a reference rate list.");

        var observations = new List<SecurityRateObservationDto>();
        var seen = new HashSet<DateOnly>();
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object
                || !row.TryGetProperty("effectiveDate", out var dateNode)
                || !DateOnly.TryParseExact(dateNode.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                throw new JsonException("A New York Fed reference rate has no readable effective date.");
            var type = row.TryGetProperty("type", out var typeNode) ? typeNode.GetString() : null;
            if (!string.Equals(type, route.Type, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"The New York Fed returned '{type}' where {route.Type} was requested. Nothing was accepted from this response.");
            if (date < start || date > end)
                continue;
            if (!seen.Add(date))
                throw new InvalidOperationException(
                    $"The New York Fed returned {series} twice for {date:yyyy-MM-dd}. Nothing was accepted from this response.");
            // A rate the publisher left out for the date is unknown. It is never read as zero.
            if (!row.TryGetProperty(route.ValueField, out var valueNode) || valueNode.ValueKind == JsonValueKind.Null)
                continue;
            if (valueNode.ValueKind != JsonValueKind.Number || !SecurityScheduleDecimal.TryRead(valueNode, out var value))
                throw new JsonException($"The New York Fed {series} value for {date:yyyy-MM-dd} is not a number.");
            var revision = row.TryGetProperty("revisionIndicator", out var revisionNode) ? revisionNode.GetString() : null;
            observations.Add(new SecurityRateObservationDto(
                ProviderName, series, value, valueNode.GetRawText(), route.Unit, route.Unit == SecurityRateUnit.IndexLevel ? "Index level" : "Percent", date,
                PublishedAt: null, VintageDate: null, VintageEndDate: null, retrievedAt,
                string.IsNullOrWhiteSpace(revision)
                    ? UnchangedTransformation
                    : $"{UnchangedTransformation}; publisher revision indicator '{revision.Trim()}'",
                SecurityRateObservationKind.ObservedFixing, "USD"));
        }

        return observations.OrderBy(static observation => observation.ObservationDate).ToArray();
    }

    private sealed record SeriesRoute(string Path, string Type, string ValueField, SecurityRateUnit Unit, string Description);
}
