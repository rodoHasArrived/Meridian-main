using System;
using System.Collections.Generic;
using Meridian.Contracts.Api;
using Meridian.Contracts.Api.Quality;

namespace Meridian.Ui.Services.DataQuality;

/// <summary>
/// Groups formatted dashboard quality metrics and rows with availability, partial-state, and version information.
/// </summary>
public sealed class DataQualityPresentationSnapshot
{
    public bool IsAvailable { get; init; }
    /// <summary>The host did not supply a recent alert list. This differs from a confirmed empty list.</summary>
    public bool AlertsUnavailable { get; init; }
    public bool IsPartial { get; init; }
    public string DashboardVersion { get; init; } = string.Empty;
    public double OverallScore { get; init; }
    public string OverallScoreText { get; init; } = "--";
    public string OverallGradeText { get; init; } = "--";
    public string StatusText { get; init; } = "--";
    public string ScoreTone { get; init; } = DataQualityVisualTones.Success;
    public string LastUpdateText { get; init; } = "Last updated: --";
    public string LatencyText { get; init; } = "--";
    public string CompletenessText { get; init; } = "--";
    public string HealthyFilesText { get; init; } = "--";
    public string WarningFilesText { get; init; } = "--";
    public string CriticalFilesText { get; init; } = "--";
    public string GapsCountText { get; init; } = "--";
    public string GapsTone { get; init; } = DataQualityVisualTones.Success;
    public string ErrorsCountText { get; init; } = "--";
    public string ErrorsTone { get; init; } = DataQualityVisualTones.Success;
    public string UnacknowledgedText { get; init; } = "--";
    public string TotalActiveAlertsText { get; init; } = "--";
    public string AlertCountBadgeText { get; init; } = "0";
    public bool IsAlertCountBadgeVisible { get; init; }
    public string CrossedMarketCount { get; init; } = "--";
    public string StaleDataCount { get; init; } = "--";
    public string InvalidPriceCount { get; init; } = "--";
    public string InvalidVolumeCount { get; init; } = "--";
    public string MissingDataCount { get; init; } = "--";
    public string LastCheckTimeText { get; init; } = "--";
    public string NextCheckText { get; init; } = "--";
    public double CheckProgressValue { get; init; }
    public string P50Text { get; init; } = "--";
    public string P75Text { get; init; } = "--";
    public string P90Text { get; init; } = "--";
    public string P95Text { get; init; } = "--";
    public string P99Text { get; init; } = "--";
    public IReadOnlyList<DataQualitySymbolPresentation> Symbols { get; init; } = Array.Empty<DataQualitySymbolPresentation>();
    public IReadOnlyList<DataQualityGapPresentation> Gaps { get; init; } = Array.Empty<DataQualityGapPresentation>();
    public IReadOnlyList<DataQualityAlertPresentation> Alerts { get; init; } = Array.Empty<DataQualityAlertPresentation>();
    public IReadOnlyList<DataQualityAnomalyPresentation> Anomalies { get; init; } = Array.Empty<DataQualityAnomalyPresentation>();
}

/// <summary>
/// Presents a symbol's quality grade, coverage, freshness, component scores, and issue details.
/// </summary>
public sealed class DataQualitySymbolPresentation
{
    public string Symbol { get; init; } = string.Empty;
    public double Score { get; init; }
    public string ScoreFormatted { get; init; } = string.Empty;
    public string Grade { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string Issues { get; init; } = string.Empty;
    public DateTimeOffset LastUpdate { get; init; }
    public string LastUpdateFormatted { get; init; } = string.Empty;
    public string ExpectedEventsText { get; init; } = "--";
    public int GapCount { get; init; }
    public int AnomalyCount { get; init; }
    public IReadOnlyList<QualityComponentResponse> Components { get; init; } = Array.Empty<QualityComponentResponse>();
    public IReadOnlyList<QualityProviderFreshnessResponse> ProviderFreshness { get; init; } = Array.Empty<QualityProviderFreshnessResponse>();
    public IReadOnlyList<string> IssueDetails { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Presents a versioned data gap with repair eligibility and any disabled-action reason.
/// </summary>
public sealed class DataQualityGapPresentation
{
    public string GapId { get; init; } = string.Empty;
    public string Symbol { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Duration { get; init; } = string.Empty;
    public string DashboardVersion { get; init; } = string.Empty;
    public string? Provider { get; init; }
    public DateTimeOffset From { get; init; }
    public DateTimeOffset To { get; init; }
    public bool CanRepair { get; init; }
    public string? DisabledReason { get; init; }

    public QualityGapRepairTarget? RepairTarget => CanRepair && !string.IsNullOrWhiteSpace(Provider) &&
        !string.IsNullOrWhiteSpace(GapId) && !string.IsNullOrWhiteSpace(Symbol) &&
        !string.IsNullOrWhiteSpace(DashboardVersion) && From != default && To >= From
        ? new(GapId, Symbol, Provider, DashboardVersion, From, To) : null;
}

/// <summary>The reviewed gap interval is distinct from the provider's day-based acquisition window.</summary>
public sealed record QualityGapRepairTarget(
    string GapId, string Symbol, string Provider, string DashboardVersion, DateTimeOffset From, DateTimeOffset To)
{
    public bool ConfirmedBy(ApiResponse<QualityGapRemediationResponse>? response) =>
        response is { Success: true, StatusCode: 200, Data: { Status: "Completed" } result } &&
        result.GapId == GapId && result.DashboardVersion == DashboardVersion &&
        string.Equals(result.Symbol, Symbol, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(result.Provider, Provider, StringComparison.OrdinalIgnoreCase) &&
        result.GapStart == From && result.GapEnd == To &&
        !string.IsNullOrWhiteSpace(result.IdempotencyKey);
}

/// <summary>
/// Presents a symbol quality alert with its severity and semantic visual tone.
/// </summary>
public sealed class DataQualityAlertPresentation
{
    public string Id { get; init; } = string.Empty;
    public string Symbol { get; init; } = string.Empty;
    public string AlertType { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public string Severity { get; init; } = string.Empty;
    public string SeverityTone { get; init; } = DataQualityVisualTones.Info;
}

/// <summary>
/// Presents an anomaly's symbol, description, time, category, and semantic severity tone.
/// </summary>
public sealed class DataQualityAnomalyPresentation
{
    public string Symbol { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Timestamp { get; init; } = string.Empty;
    public string Type { get; init; } = string.Empty;
    public string SeverityTone { get; init; } = DataQualityVisualTones.Info;
}

/// <summary>
/// Source agreement for one symbol: what each provider recorded and where simultaneous
/// observations differed by more than tolerance. No provider is ranked or recommended.
/// </summary>
public sealed class DataQualityProviderComparisonPresentation
{
    public string Symbol { get; init; } = string.Empty;

    /// <summary>Stable status code from the shared contract, or <c>unavailable</c> when the host could not answer.</summary>
    public string StatusCode { get; init; } = "unavailable";
    public string StatusText { get; init; } = "Unavailable";
    public string ExplanationText { get; init; } = string.Empty;
    public string ScopeText { get; init; } = string.Empty;
    public string CoverageText { get; init; } = string.Empty;
    public string ComparedAtText { get; init; } = string.Empty;
    public string MethodText { get; init; } = string.Empty;
    public IReadOnlyList<DataQualityProviderComparisonItem> Providers { get; init; } = Array.Empty<DataQualityProviderComparisonItem>();
    public IReadOnlyList<DataQualitySourceDisagreementItem> Disagreements { get; init; } = Array.Empty<DataQualitySourceDisagreementItem>();
}

/// <summary>
/// Presents what one provider recorded on the compared date.
/// </summary>
public sealed class DataQualityProviderComparisonItem
{
    public string Name { get; init; } = string.Empty;
    public string ObservationsText { get; init; } = "--";
    public string ObservedRangeText { get; init; } = "--";
    public string IntervalsText { get; init; } = "--";
    public string FreshnessText { get; init; } = "--";
    public string EvidenceText => $"{Name} · {ObservationsText} · {ObservedRangeText} · {IntervalsText} · last seen {FreshnessText}";
}

/// <summary>
/// Presents one recorded difference between two providers with the tolerance it was judged against.
/// </summary>
public sealed class DataQualitySourceDisagreementItem
{
    public string ObservedAtText { get; init; } = string.Empty;
    public string Field { get; init; } = string.Empty;
    public string ValuesText { get; init; } = string.Empty;
    public string DifferenceText { get; init; } = string.Empty;
    public string ToleranceText { get; init; } = string.Empty;
    public string Severity { get; init; } = string.Empty;
    public bool Informational { get; init; }
    public string EvidenceText => $"{ObservedAtText} · {Field} · {Severity} · {ValuesText} · absolute difference {DifferenceText} · {ToleranceText}";
}

/// <summary>
/// Groups a symbol's detailed quality metrics, heatmap cells, and issue rows for display.
/// </summary>
public sealed class DataQualitySymbolDrilldownPresentation
{
    public string HeaderText { get; init; } = string.Empty;
    public string ScoreText { get; init; } = string.Empty;
    public string ScoreTone { get; init; } = DataQualityVisualTones.Success;
    public string CompletenessText { get; init; } = "--";
    public string GapsText { get; init; } = "--";
    public string ErrorsText { get; init; } = "--";
    public string LatencyText { get; init; } = "--";
    public IReadOnlyList<DataQualityHeatmapCellPresentation> HeatmapCells { get; init; } = Array.Empty<DataQualityHeatmapCellPresentation>();
    public IReadOnlyList<DataQualityDrilldownIssuePresentation> Issues { get; init; } = Array.Empty<DataQualityDrilldownIssuePresentation>();
}

/// <summary>
/// Presents one labeled quality heatmap cell with a score, visual tone, and tooltip.
/// </summary>
public sealed class DataQualityHeatmapCellPresentation
{
    public string Label { get; init; } = string.Empty;
    public int Score { get; init; }
    public string Tone { get; init; } = DataQualityVisualTones.Success;
    public string Tooltip { get; init; } = string.Empty;
}

/// <summary>
/// Presents a timestamped quality issue with its semantic visual tone.
/// </summary>
public sealed class DataQualityDrilldownIssuePresentation
{
    public string Description { get; init; } = string.Empty;
    public string Timestamp { get; init; } = string.Empty;
    public string Tone { get; init; } = DataQualityVisualTones.Info;
}

/// <summary>
/// Defines semantic tone names shared by data-quality presentation models.
/// </summary>
public static class DataQualityVisualTones
{
    public const string Success = "Success";
    public const string Info = "Info";
    public const string Warning = "Warning";
    public const string Error = "Error";
    public const string Muted = "Muted";
}
