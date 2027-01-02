using Meridian.Contracts.FundStructure;

namespace Meridian.PortfolioRecords.Accounts;

/// <summary>Current margin evidence for both account readiness and the physical account profile.</summary>
public static class MarginSnapshotSelection
{
    /// <summary>A scheduled snapshot cannot clear or create a current margin call.</summary>
    public static MarginSnapshotDto? LatestEffective(IEnumerable<MarginSnapshotDto> snapshots, DateTimeOffset asOf) =>
        snapshots.Where(row => row.EffectiveAt <= asOf).MaxBy(row => (row.EffectiveAt, row.RecordedAt));
}
