using Meridian.Strategies.Artifacts;
using Meridian.Strategies.Models;
using Microsoft.Extensions.Logging;

namespace Meridian.Strategies.Services;

public sealed partial class PromotionService
{
    /// <summary>
    /// Attaches a retained walk-forward report to the run it was derived for. The figures come from
    /// the report, never from the caller. The optional scope must exactly match the run's retained
    /// tenant and company.
    /// </summary>
    public async Task<WalkForwardEvidenceResult> RecordWalkForwardEvidenceAsync(
        string runId,
        string reportId,
        StrategyRunReadScope? scope,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reportId);

        var run = await FindRunAsync(runId, scope, ct).ConfigureAwait(false);
        if (run is null)
            return new WalkForwardEvidenceResult(null, null);

        var (evidence, refusal) = await ResolveWalkForwardReportAsync(run, reportId, ct).ConfigureAwait(false);
        if (evidence is null)
            return new WalkForwardEvidenceResult(null, refusal);

        await _repository.RecordRunAsync(run with { WalkForwardEvidence = evidence }, ct).ConfigureAwait(false);

        // The run id arrives from the API route; strip line endings so a crafted value
        // cannot forge additional log entries.
        _logger.LogInformation(
            "Recorded walk-forward report {ReportId} for run {RunId}: oosSharpe={OosSharpe:F3}, degradation={Degradation:F3}, windows={Windows}",
            evidence.ReportId,
            runId.ReplaceLineEndings(string.Empty),
            evidence.OutOfSampleSharpeRatio,
            evidence.DegradationRatio,
            evidence.WindowCount);

        return new WalkForwardEvidenceResult(evidence, null);
    }

    /// <summary>
    /// Reads the retained report again and checks it supports exactly this run. Figures already on
    /// the run are not trusted: they may predate retained reports or have been recorded by hand.
    /// </summary>
    private async Task<(StrategyRunWalkForwardEvidence? Evidence, string? Refusal)> ResolveWalkForwardReportAsync(
        StrategyRunEntry run,
        string? reportId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reportId))
            return (null, "Recorded walk-forward evidence is not tied to a retained report. Derive one from retained backtests of this revision.");
        if (_walkForwardReports is null)
            return (null, "Retained walk-forward reports are unavailable.");

        var report = await _walkForwardReports.FindAsync(reportId, ct).ConfigureAwait(false);
        if (report is null)
            return (null, "The retained walk-forward report was not found or no longer matches its id.");
        if (!string.Equals(report.RunId, run.RunId, StringComparison.Ordinal) ||
            !StrategyArtifact.IsValidId(run.StrategyArtifactId) ||
            !string.Equals(report.StrategyArtifactId, run.StrategyArtifactId, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(run.InputHashSha256) ||
            !string.Equals(report.InputHashSha256, run.InputHashSha256, StringComparison.Ordinal))
            return (null, "The retained walk-forward report does not match this run's strategy artifact and inputs.");

        var evidence = report.ToEvidence();
        return evidence.Validate() is { } invalid ? (null, invalid) : (evidence, null);
    }
}
