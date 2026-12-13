using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;

namespace Meridian.Contracts.ReferenceRates;

[JsonConverter(typeof(JsonStringEnumConverter<FredEconomicAcquisitionMode>))]
public enum FredEconomicAcquisitionMode { LatestAvailable, HistoricalAsOf, InitialRelease, AllVintages, RevisionHistory, SelectedVintageDates }

/// <summary>Native, untransformed economic levels only. Dates describe provider information, not publication instants.</summary>
public sealed record FredEconomicDatasetRequest(string SeriesId, DateOnly From, DateOnly Through,
    FredEconomicAcquisitionMode Mode, DateOnly? AsOf = null, DateOnly? VintageStart = null,
    IReadOnlyList<DateOnly>? VintageDates = null, int PageSize = 10000,
    string Units = "lin", string? Frequency = null, string? AggregationMethod = null);

public sealed record FredEconomicRevision(DateOnly ObservationDate, DateOnly RealtimeStart,
    DateOnly RealtimeEnd, string OriginalValue, decimal? Value);

public sealed record FredEconomicEvidence(string RawJson, string Sha256);

/// <summary>A complete bounded real-time window, with source metadata for that window.</summary>
public sealed record FredEconomicDatasetSlice(DateOnly VintageStart, DateOnly VintageEnd, int OutputType,
    string NativeUnits, string NativeFrequency, string SeasonalAdjustment,
    IReadOnlyList<FredEconomicRevision> Observations, FredEconomicEvidence Metadata,
    IReadOnlyList<FredEconomicEvidence> Pages);

/// <summary>Only constructed after every requested window and page passes acquisition admission.</summary>
public sealed record FredEconomicDataset(FredEconomicDatasetRequest Request, DateTimeOffset RetrievedAt,
    IReadOnlyList<FredEconomicDatasetSlice> Slices)
{
    public const string ProviderId = "fred";
    public const string NormalizationPolicy = "fred-native-level-date-evidence-v1";

    /// <summary>Scope-independent request identity; content identity additionally includes exact retained evidence.</summary>
    public string RequestIdentity => Sha256Digest.ComputeUtf8(
        ProviderId + "\n" + NormalizationPolicy + "\n"
        + System.Text.Json.JsonSerializer.Serialize(Request, FredEconomicJsonContext.Default.FredEconomicDatasetRequest)
        + "\n" + string.Join(";", Slices.Select(slice => FormattableString.Invariant(
            $"{slice.VintageStart:yyyy-MM-dd}/{slice.VintageEnd:yyyy-MM-dd}/{slice.OutputType}"))));

    public int ObservationCount => Slices.Sum(slice => slice.Observations.Count);
}

[JsonConverter(typeof(JsonStringEnumConverter<FredEconomicAdmissionStatus>))]
public enum FredEconomicAdmissionStatus { Available, Missing, NotCovered, NotPointInTime, Stale }

public sealed record FredEconomicAdmission(FredEconomicAdmissionStatus Status, DateOnly KnowledgeDate,
    string SeriesId, string? NativeUnits, FredEconomicRevision? Observation, string Reason);

/// <summary>Research-only availability rules. Never grants contractual fixing or execution authority.</summary>
public static class FredEconomicInformationAdmission
{
    public const string PolicyId = "fred-date-only-conservative-v1";

    // FRED provides dates, not a publication clock. A 12-hour UTC buffer after the end
    // of a vintage day is intentionally conservative for US releases; no same-day admission.
    public static DateOnly IntradayKnowledgeDate(DateTimeOffset decisionAt)
        => DateOnly.FromDateTime(decisionAt.UtcDateTime.AddHours(-12)).AddDays(-1);

    public static FredEconomicAdmission AtDecision(FredEconomicDataset dataset, DateTimeOffset decisionAt,
        int maxObservationAgeDays) => AtCompletedDate(dataset, IntradayKnowledgeDate(decisionAt), maxObservationAgeDays);

    /// <summary>Only call for a completed information date, not the timestamp of an intraday decision.</summary>
    public static FredEconomicAdmission AtCompletedDate(FredEconomicDataset dataset, DateOnly knowledgeDate,
        int maxObservationAgeDays)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        ArgumentOutOfRangeException.ThrowIfNegative(maxObservationAgeDays);
        FredEconomicAdmission Result(FredEconomicAdmissionStatus status, string reason,
            FredEconomicDatasetSlice? slice = null, FredEconomicRevision? row = null)
            => new(status, knowledgeDate, dataset.Request.SeriesId, slice?.NativeUnits, row, reason);

        if (dataset.Request.Mode is FredEconomicAcquisitionMode.LatestAvailable or FredEconomicAcquisitionMode.InitialRelease)
            return Result(FredEconomicAdmissionStatus.NotPointInTime,
                "Latest-only and initial-release-only populations cannot establish a revised historical snapshot.");

        var slices = dataset.Slices.Where(slice => slice.VintageStart <= knowledgeDate && knowledgeDate <= slice.VintageEnd).ToArray();
        if (slices.Length != 1)
            return Result(FredEconomicAdmissionStatus.NotCovered, "No unique retained source window covers the requested knowledge date.");
        var selected = slices[0];
        var eligible = selected.Observations.Where(row => row.ObservationDate <= knowledgeDate
            && row.RealtimeStart <= knowledgeDate && knowledgeDate <= row.RealtimeEnd).ToArray();
        if (eligible.Length == 0)
            return Result(FredEconomicAdmissionStatus.Missing, "No eligible observation had been released in the retained population.", selected);
        var latestDate = eligible.Max(row => row.ObservationDate);
        var latest = eligible.Where(row => row.ObservationDate == latestDate).ToArray();
        if (latest.Length != 1)
            return Result(FredEconomicAdmissionStatus.NotCovered, "Conflicting eligible revisions.", selected);
        var row = latest[0];
        // An explicit missing latest row blocks carry-forward of an earlier numeric value.
        if (row.Value is null)
            return Result(FredEconomicAdmissionStatus.Missing, "The most recent eligible observation is explicitly missing.", selected, row);
        if (knowledgeDate.DayNumber - row.ObservationDate.DayNumber > maxObservationAgeDays)
            return Result(FredEconomicAdmissionStatus.Stale, "The latest eligible economic observation exceeds the declared age limit.", selected, row);
        return Result(FredEconomicAdmissionStatus.Available, "Eligible under the completed-date information policy.", selected, row);
    }
}

/// <summary>Bounded operator preview. The full source response is retained in the scoped receipt.</summary>
public sealed record FredEconomicDatasetPreview(string ReceiptSha256, string RequestIdentity,
    FredEconomicAcquisitionMode Mode, string SeriesId, DateTimeOffset RetrievedAt,
    string? ConnectorRevision, string AdmissionPolicy, int ObservationCount,
    IReadOnlyList<string> NativeUnits, IReadOnlyList<FredEconomicWindowPreview> Windows,
    IReadOnlyList<FredEconomicRevision> Observations, bool ConnectorBound = false,
    FredEconomicConnectorBinding? Connector = null);

public sealed record FredEconomicWindowPreview(DateOnly VintageStart, DateOnly VintageEnd,
    string NativeUnits, string NativeFrequency, string SeasonalAdjustment, int Count);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(FredEconomicDatasetPreview))]
[JsonSerializable(typeof(FredEconomicDatasetRequest))]
[JsonSerializable(typeof(FredEconomicDataset))]
[JsonSerializable(typeof(FredEconomicAdmission))]
public partial class FredEconomicJsonContext : JsonSerializerContext;
