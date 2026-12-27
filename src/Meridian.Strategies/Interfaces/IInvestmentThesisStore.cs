using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Interfaces;

/// <summary>What one stored line of a thesis history records.</summary>
public static class InvestmentThesisEventKinds
{
    public const string Stated = "stated";
    public const string Revised = "revised";
    public const string CandidateLinked = "candidate-linked";
    public const string CandidateWithdrawn = "candidate-withdrawn";
    public const string Concluded = "concluded";
    public const string Retired = "retired";
}

/// <summary>
/// One retained event of a thesis, with the tenant and company it was recorded in. Exactly one of
/// the payloads is set, according to <see cref="Kind"/>.
/// </summary>
public sealed record StoredInvestmentThesisEvent(
    string ThesisId,
    int Sequence,
    string Kind,
    string? TenantId,
    string? CompanyId,
    string Actor,
    DateTimeOffset At,
    InvestmentThesisRevisionDto? Revision = null,
    InvestmentThesisCandidateDto? Candidate = null,
    string? WithdrawnCandidateId = null,
    string? Reason = null,
    InvestmentThesisConclusionDto? Conclusion = null,
    StrategyRetirementDto? Retirement = null);

/// <summary>What the store holds. A line that cannot be read is counted, never repaired or ignored.</summary>
public sealed record InvestmentThesisLoad(IReadOnlyList<StoredInvestmentThesisEvent> Events, int UnreadableLines)
{
    /// <summary>The lines that could not be read, as stored.</summary>
    public IReadOnlyList<string> UnreadableText { get; init; } = [];
}

/// <summary>Append-only store of thesis events. An event is never rewritten.</summary>
public interface IInvestmentThesisStore
{
    /// <summary>Every readable event in the order recorded, and how many lines could not be read.</summary>
    Task<InvestmentThesisLoad> LoadAsync(CancellationToken ct = default);

    /// <summary>
    /// Appends the event <paramref name="create"/> builds from the events already retained for
    /// <paramref name="thesisId"/>. The read and the append happen under one lock, so two callers
    /// cannot both be given the same sequence. Returning null appends nothing.
    /// </summary>
    async Task<StoredInvestmentThesisEvent?> AppendAsync(
        string thesisId,
        Func<IReadOnlyList<StoredInvestmentThesisEvent>, StoredInvestmentThesisEvent?> create,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(create);
        var appended = await AppendManyAsync(
            thesisId, existing => create(existing) is { } created ? [created] : [], ct).ConfigureAwait(false);
        return appended.Count == 0 ? null : appended[0];
    }

    /// <summary>
    /// Appends every event <paramref name="create"/> builds, in order, as one write: either all
    /// are retained or none. An empty list appends nothing.
    /// </summary>
    Task<IReadOnlyList<StoredInvestmentThesisEvent>> AppendManyAsync(
        string thesisId,
        Func<IReadOnlyList<StoredInvestmentThesisEvent>, IReadOnlyList<StoredInvestmentThesisEvent>> create,
        CancellationToken ct = default);
}
