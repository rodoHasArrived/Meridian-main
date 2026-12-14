using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Interfaces;

/// <summary>A retained review with the tenant and company it was recorded in.</summary>
public sealed record StoredStrategyRunReview(string? TenantId, string? CompanyId, StrategyRunReviewDto Review);

/// <summary>What the store holds. A line that cannot be read is counted, never repaired or ignored.</summary>
public sealed record StrategyRunReviewLoad(IReadOnlyList<StoredStrategyRunReview> Reviews, int UnreadableLines);

/// <summary>Append-only store of reviews of paper and live runs. A review is never rewritten.</summary>
public interface IStrategyRunReviewStore
{
    /// <summary>Every readable review in the order recorded, and how many lines could not be read.</summary>
    Task<StrategyRunReviewLoad> LoadAsync(CancellationToken ct = default);

    /// <summary>
    /// Appends the review <paramref name="create"/> builds from the reviews already retained for
    /// <paramref name="runId"/>. The read and the append happen under one lock, so two reviewers
    /// cannot both be given the same sequence. Returning null appends nothing.
    /// </summary>
    Task<StoredStrategyRunReview?> AppendAsync(
        string runId,
        Func<IReadOnlyList<StoredStrategyRunReview>, StoredStrategyRunReview?> create,
        CancellationToken ct = default);
}

/// <summary>What a retained review of a paper run means for promoting that run to live.</summary>
public interface IPaperReviewPromotionEvidence
{
    /// <summary>
    /// The reason a live promotion of <paramref name="paperRun"/> is held back by its latest
    /// retained review, or null when no review holds it.
    /// </summary>
    Task<string?> GetLivePromotionHoldAsync(
        Models.StrategyRunEntry paperRun, Services.StrategyRunReadScope? scope, CancellationToken ct = default);

    /// <summary>
    /// Why the review <paramref name="reviewId"/> cannot be cited for a live promotion of
    /// <paramref name="paperRun"/>, or null when it can.
    /// </summary>
    Task<string?> VerifyCitationAsync(
        Models.StrategyRunEntry paperRun, Services.StrategyRunReadScope? scope, string reviewId, CancellationToken ct = default);
}
