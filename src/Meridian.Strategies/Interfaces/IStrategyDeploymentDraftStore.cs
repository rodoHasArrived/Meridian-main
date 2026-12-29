using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Interfaces;

/// <summary>What one stored line of a deployment draft history records.</summary>
public static class StrategyDeploymentDraftEventKinds
{
    public const string Created = "created";
    public const string Revised = "revised";
    public const string Withdrawn = "withdrawn";
}

/// <summary>The run a draft was written for. Retained once, with the first wording, and never changed.</summary>
public sealed record StoredStrategyDeploymentDraftSource(
    string SourceRunId,
    string SourceRunMode,
    string TargetMode,
    string StrategyId,
    string StrategyName);

/// <summary>
/// One retained event of a deployment draft, with the tenant and company it was recorded in.
/// <see cref="Source"/> is set on the first event and <see cref="Revision"/> on every wording.
/// </summary>
public sealed record StoredStrategyDeploymentDraftEvent(
    string DraftId,
    int Sequence,
    string Kind,
    string? TenantId,
    string? CompanyId,
    string Actor,
    DateTimeOffset At,
    StoredStrategyDeploymentDraftSource? Source = null,
    StrategyDeploymentDraftRevisionDto? Revision = null,
    string? Reason = null);

/// <summary>What the store holds. A line that cannot be read is counted, never repaired or ignored.</summary>
public sealed record StrategyDeploymentDraftLoad(IReadOnlyList<StoredStrategyDeploymentDraftEvent> Events, int UnreadableLines);

/// <summary>Append-only store of deployment draft events. An event is never rewritten.</summary>
public interface IStrategyDeploymentDraftStore
{
    /// <summary>Every readable event in the order recorded, and how many lines could not be read.</summary>
    Task<StrategyDeploymentDraftLoad> LoadAsync(CancellationToken ct = default);

    /// <summary>
    /// Appends the event <paramref name="create"/> builds from the events already retained for
    /// <paramref name="draftId"/>. The read and the append happen under one lock, so two callers
    /// cannot both be given the same revision. Returning null appends nothing.
    /// </summary>
    Task<StoredStrategyDeploymentDraftEvent?> AppendAsync(
        string draftId,
        Func<IReadOnlyList<StoredStrategyDeploymentDraftEvent>, StoredStrategyDeploymentDraftEvent?> create,
        CancellationToken ct = default);
}

/// <summary>What a retained deployment draft means for a promotion that cites it.</summary>
public interface IDeploymentDraftPromotionEvidence
{
    /// <summary>
    /// Why the draft revision named by <paramref name="citation"/> (<c>{draftId}@{revision}</c>)
    /// cannot be cited for a promotion of <paramref name="sourceRun"/> to
    /// <paramref name="targetRunType"/>, or null when it can.
    /// </summary>
    Task<string?> VerifyCitationAsync(
        Models.StrategyRunEntry sourceRun,
        Models.RunType targetRunType,
        Services.StrategyRunReadScope? scope,
        string citation,
        CancellationToken ct = default);
}
