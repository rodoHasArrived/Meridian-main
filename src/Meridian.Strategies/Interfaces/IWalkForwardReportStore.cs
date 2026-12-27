using Meridian.Strategies.Models;

namespace Meridian.Strategies.Interfaces;

/// <summary>Append-only store of walk-forward reports. A report is never rewritten.</summary>
public interface IWalkForwardReportStore
{
    Task AppendAsync(RetainedWalkForwardReport report, CancellationToken ct = default);

    /// <summary>The report with this id, or null when none is retained or its content no longer matches the id.</summary>
    Task<RetainedWalkForwardReport?> FindAsync(string reportId, CancellationToken ct = default);

    /// <summary>Every intact report recorded for a run, oldest first.</summary>
    Task<IReadOnlyList<RetainedWalkForwardReport>> ListForRunAsync(string runId, CancellationToken ct = default);
}
