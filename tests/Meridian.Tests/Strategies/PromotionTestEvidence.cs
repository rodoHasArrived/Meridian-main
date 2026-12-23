using System.Collections.Concurrent;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;

namespace Meridian.Tests.Strategies;

/// <summary>Synthetic retained provenance for runs that promotion tests start from.</summary>
internal static class PromotionTestEvidence
{
    internal static readonly string ArtifactId = "sa1-" + new string('a', 64);

    /// <summary>
    /// Binds the run to a strategy artifact and, when it carries walk-forward figures, retains a
    /// report in <see cref="TestWalkForwardReportStore.Shared"/> that yields those figures for it.
    /// </summary>
    internal static StrategyRunEntry AsTestedRevision(this StrategyRunEntry run)
    {
        var bound = run.WithStrategyArtifact(run.StrategyArtifactId ?? ArtifactId);
        return bound.WalkForwardEvidence is { ReportId: null } evidence
            ? bound with { WalkForwardEvidence = TestWalkForwardReportStore.Shared.Retain(bound, evidence).ToEvidence() }
            : bound;
    }
}

internal sealed class TestWalkForwardReportStore : IWalkForwardReportStore
{
    internal static readonly TestWalkForwardReportStore Shared = new();

    private readonly ConcurrentDictionary<string, RetainedWalkForwardReport> _reports = new(StringComparer.Ordinal);

    internal RetainedWalkForwardReport Retain(StrategyRunEntry run, StrategyRunWalkForwardEvidence figures)
    {
        var day = new DateOnly(2025, 1, 1);
        var report = new RetainedWalkForwardReport(
            string.Empty, run.RunId, run.StrategyArtifactId!, run.InputHashSha256!, null, null,
            Enumerable.Range(0, figures.WindowCount).Select(index => new RetainedWalkForwardWindow(
                $"train-{index}", new string('b', 64), day, day.AddDays(1), 1d,
                $"test-{index}", new string('c', 64), day.AddDays(2 + index), day.AddDays(2 + index), 1d)).ToArray(),
            figures.OutOfSampleSharpeRatio, figures.OutOfSampleMaxDrawdownPercent, figures.DegradationRatio,
            figures.WindowCount, ["Synthetic report."], "test", figures.RecordedAt).Seal();
        _reports[report.ReportId] = report;
        return report;
    }

    public Task AppendAsync(RetainedWalkForwardReport report, CancellationToken ct = default)
    {
        _reports[report.ReportId] = report;
        return Task.CompletedTask;
    }

    public Task<RetainedWalkForwardReport?> FindAsync(string reportId, CancellationToken ct = default) =>
        Task.FromResult(_reports.GetValueOrDefault(reportId));

    public Task<IReadOnlyList<RetainedWalkForwardReport>> ListForRunAsync(string runId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<RetainedWalkForwardReport>>(
            _reports.Values.Where(report => report.RunId == runId).OrderBy(report => report.RecordedAt).ToArray());
}
