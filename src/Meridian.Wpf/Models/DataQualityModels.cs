using System.Windows.Media;
using Meridian.Ui.Services.DataQuality;
using BrushRegistry = Meridian.Wpf.Services.BrushRegistry;

namespace Meridian.Wpf.Models;

/// <summary>Single data point for the quality trend sparkline.</summary>
public sealed class TrendPoint
{
    public TrendPoint(double score, string label)
    {
        Score = score;
        Label = label;
    }

    public double Score { get; }
    public string Label { get; }
}

/// <summary>Model for symbol quality display.</summary>
public sealed class SymbolQualityModel
{
    public string Symbol { get; set; } = string.Empty;
    public double Score { get; set; }
    public string ScoreFormatted { get; set; } = string.Empty;
    public string Grade { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Issues { get; set; } = string.Empty;
    public DateTimeOffset LastUpdate { get; set; }
    public string LastUpdateFormatted { get; set; } = string.Empty;
    public string ExpectedEventsText { get; set; } = "--";
    public string StoredCompletenessText { get; set; } = "--";
    public string StreamingFreshnessText { get; set; } = "--";
    public string AdapterIntegrityText { get; set; } = "--";
    public int GapCount { get; set; }
    public int AnomalyCount { get; set; }
    public DataQualitySymbolPresentation Presentation { get; set; } = new();
}

/// <summary>Model for gap display.</summary>
public sealed record GapModel
{
    public string GapId { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Duration { get; set; } = string.Empty;
    public string DashboardVersion { get; set; } = string.Empty;
    public string? Provider { get; set; }
    public bool CanRepair { get; set; }
    public QualityGapRepairTarget? RepairTarget { get; init; }
    public string? DisabledReason { get; set; }
}

/// <summary>Model for alert display.</summary>
public sealed class AlertModel
{
    public string Id { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public string AlertType { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string Severity { get; set; } = string.Empty;
    public Brush SeverityBrush { get; set; } = Brushes.Gray;
    public bool HasAlertId => !string.IsNullOrWhiteSpace(Id);
    public string AcknowledgeName => HasAlertId
        ? $"Acknowledge {Severity} {AlertType} alert for {Symbol}, {Id}"
        : "Acknowledgement unavailable because the alert has no identifier";
}

/// <summary>Model for anomaly display.</summary>
public sealed class AnomalyModel
{
    public string Symbol { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Timestamp { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public SolidColorBrush SeverityColor { get; set; } = BrushRegistry.MutedText;
}

/// <summary>Model for symbol drilldown issue display.</summary>
public sealed class DrilldownIssue
{
    public string Description { get; set; } = string.Empty;
    public string Timestamp { get; set; } = string.Empty;
    public SolidColorBrush SeverityBrush { get; set; } = BrushRegistry.MutedText;
}
