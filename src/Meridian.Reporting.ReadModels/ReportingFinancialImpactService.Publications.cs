using Meridian.Reporting;

namespace Meridian.Ui.Shared.Services;

public sealed partial class ReportingFinancialImpactService
{
    /// <summary>Derive the affected current releases from server-owned evidence. Clients cannot submit a narrowed list.</summary>
    public async Task<IReadOnlyList<FinancialImpactTarget>> AffectedPublicationsAsync(
        FinancialCorrectionSimulationDto simulation, ReportAccessQueryContext access, CancellationToken ct = default)
    {
        var population = await FindAsync(Dependencies(simulation.Proposal), access, ct: ct).ConfigureAwait(false);
        var releases = new List<GovernedReportingRun>();
        foreach (var page in population.Runs.Chunk(IReportingGovernanceTransaction.MaximumRunReadBatchSize))
        {
            var governed = await evidence.GovernedAsync(access.TenantId!, page.Select(item => item.Report.RunId).ToArray(), ct)
                .ConfigureAwait(false);
            foreach (var match in page)
            {
                if (governed.GetValueOrDefault(match.Report.RunId) is not { Release: not null } run)
                    continue;
                if (match.SnapshotHash != run.Snapshot.SnapshotHash || match.Report.Revision != run.Revision)
                    throw new ReportingGovernanceConcurrencyException("A publication changed during impact registration. Refresh and retry.");
                releases.Add(run);
            }
        }
        return releases.GroupBy(run => run.SeriesId).Select(group => group.MaxBy(item => item.Revision)!)
            .Select(run => new FinancialImpactTarget(run.RunId, run.Snapshot.SnapshotHash, run.Release!.ManifestHash)).ToArray();
    }
}
