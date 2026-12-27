using System.Text.Json.Serialization;

namespace Meridian.Contracts.FixedIncome;

/// <summary>
/// One scheduled recheck. Changes are since the last time each bond could be judged, not since the
/// study was saved, so a change is reported once. <see cref="Error"/> is set when nothing was judged.
/// </summary>
public sealed record BondOpportunityMonitorRun(DateTimeOffset RanAtUtc, DateOnly AsOf, DateOnly SettlementDate,
    int Shortlisted, IReadOnlyList<BondOpportunityChange> Joined, IReadOnlyList<BondOpportunityChange> Left,
    IReadOnlyList<BondOpportunityChange> Unresolved, bool NeedsReview, string? Error = null);

/// <summary>Scheduled rechecks of one study, newest run first. The study itself never changes.</summary>
public sealed record BondOpportunityMonitor(Guid StudyId, string StudyName, bool Enabled, string EnabledBy,
    DateTimeOffset EnabledAtUtc, IReadOnlyList<BondOpportunityMonitorRun> Runs,
    DateTimeOffset? ReviewedThroughUtc = null, string? ReviewedBy = null)
{
    /// <summary>Runs recorded after the last review that a person should look at.</summary>
    [JsonIgnore]
    public IReadOnlyList<BondOpportunityMonitorRun> AwaitingReview =>
        [.. Runs.Where(run => run.NeedsReview && (ReviewedThroughUtc is null || run.RanAtUtc > ReviewedThroughUtc))];

    public int RunsAwaitingReview => AwaitingReview.Count;
}

public sealed record BondOpportunityMonitorRequest(bool Enabled);

/// <summary><see cref="ThroughUtc"/> is the newest run the reviewer saw; a later one stays unreviewed.</summary>
public sealed record BondOpportunityMonitorReviewRequest(DateTimeOffset ThroughUtc);

/// <summary>
/// The stored monitor: its public history, whose data it may read, and the rows the next run is
/// compared with. A bond that could not be judged keeps its last judged row there.
/// </summary>
public sealed record BondOpportunityMonitorState(string TenantId, string CompanyId, BondOpportunityMonitor Monitor,
    DateOnly? LastJudgedAsOf, DateTimeOffset? LastAttemptUtc, IReadOnlyList<BondOpportunityRow>? Baseline);

/// <summary><see cref="Unreadable"/> counts stored schedules that failed verification, so a stopped one is not silent.</summary>
public sealed record BondOpportunityMonitorList(IReadOnlyList<BondOpportunityMonitorState> States, int Unreadable);

/// <summary>What one pass did. <see cref="Failed"/> includes schedules that could not be read.</summary>
public sealed record BondOpportunityMonitorPass(DateOnly AsOf, int Monitored, int Ran, int Failed, int NotDue);

public interface IBondOpportunityMonitorStore
{
    Task<BondOpportunityMonitorState?> GetAsync(string tenantId, string companyId, Guid studyId, CancellationToken ct = default);

    Task<BondOpportunityMonitorList> ListAsync(string tenantId, string companyId, CancellationToken ct = default);

    /// <summary>Every enabled monitor in every scope, each only from the folder of the scope it names.</summary>
    Task<BondOpportunityMonitorList> ListEnabledAsync(CancellationToken ct = default);

    /// <summary>Applies one change to the current state. Returning null from <paramref name="change"/> writes nothing.</summary>
    Task<BondOpportunityMonitorState?> UpdateAsync(string tenantId, string companyId, Guid studyId,
        Func<BondOpportunityMonitorState?, BondOpportunityMonitorState?> change, CancellationToken ct = default);
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(BondOpportunityMonitorState))]
public partial class BondOpportunityMonitorJsonContext : JsonSerializerContext;
