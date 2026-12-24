using System.Windows.Media;
using BrushRegistry = Meridian.Wpf.Services.BrushRegistry;

namespace Meridian.Wpf.Models;

/// <summary>Symbol progress information for backfill tracking.</summary>
public sealed class SymbolProgressInfo
{
    public string Symbol { get; set; } = string.Empty;
    public string RangeText { get; set; } = "Range unavailable";
    public string CurrentProvider { get; set; } = "Awaiting provider";
    public string FallbackAttemptText { get; set; } = "Awaiting attempt";
    public string RetryText { get; set; } = "Initial try";
    public double Progress { get; set; }
    public string ProgressText { get; set; } = "0.0%";
    public string BarsText { get; set; } = string.Empty;
    public string StatusText { get; set; } = string.Empty;
    public string TimeText { get; set; } = string.Empty;
    public string ErrorText { get; set; } = string.Empty;
    public SolidColorBrush StatusBackground { get; set; } = BrushRegistry.NeutralBackground;
}

/// <summary>Scheduled job information.</summary>
public sealed class ScheduledJobInfo
{
    public string Name { get; set; } = string.Empty;
    public string NextRun { get; set; } = string.Empty;
}

/// <summary>Resumable job information for checkpoint-based resume.</summary>
public sealed class ResumableJobInfo
{
    public string JobId { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
    public string SymbolsSummary { get; set; } = string.Empty;
    public int PendingCount { get; set; }
    public long TotalBarsDownloaded { get; set; }
    public string DateRange { get; set; } = string.Empty;
    public string Interval { get; init; } = string.Empty;
    public string RemainingSymbols { get; init; } = string.Empty;
    public string? ResumeBlockReason { get; init; }
    public string? LastIssue { get; init; }
    public bool CanResume => PendingCount > 0 && ResumeBlockReason is null;
    public string ResumeLabel => $"Resume {Provider} {Interval} backfill for {PendingCount} symbols using retained coverage, {DateRange}";
}

/// <summary>File inventory and volume estimate for one selected instrument.</summary>
public sealed class GapAnalysisItem
{
    public string Symbol { get; init; } = string.Empty;
    public string EstimatedBars { get; init; } = string.Empty;
    public string FileCount { get; init; } = string.Empty;
    public string FileRange { get; init; } = string.Empty;
}
