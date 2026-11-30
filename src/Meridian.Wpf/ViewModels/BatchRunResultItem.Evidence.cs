using System.Text.Json;
using Meridian.Ui.Services.Services;

namespace Meridian.Wpf.ViewModels;

public sealed partial class BatchRunResultItem
{
    public string EffectiveValueText { get; init; } = "Unverified";
    public string EvidenceSummary { get; init; } = "No retained request evidence supplied.";

    public static BatchRunResultItem FromEvidence(BatchSensitivityRunEvidence run)
    {
        if (run.SchemaVersion != 1)
            throw new InvalidDataException("Unsupported retained sensitivity evidence version.");
        return new BatchRunResultItem
        {
            ParametersSummary = $"{run.ParameterKey}={run.RequestedValue}",
            EffectiveValueText = run.EffectiveValue?.ToString("G29") ?? "Unverified",
            Status = run.Status,
            TotalReturnText = "-", SharpeRatioText = "-", MaxDrawdownText = "-", NetPnlText = "-",
            TradesText = "-", EventsText = "-", DurationText = $"{run.DurationMs:N0} ms",
            ErrorMessage = run.Error ?? string.Empty,
            EvidenceSummary = JsonSerializer.Serialize(run, new JsonSerializerOptions { WriteIndented = true })
        };
    }
}
