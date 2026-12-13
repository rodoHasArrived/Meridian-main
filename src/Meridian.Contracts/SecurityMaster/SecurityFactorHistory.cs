using System.Text.Json.Serialization;

namespace Meridian.Contracts.SecurityMaster;

/// <summary>Where a dated factor point comes from.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SecurityFactorSource>))]
public enum SecurityFactorSource
{
    /// <summary>A point of the declared factor schedule in the security's terms.</summary>
    TermsSchedule,

    /// <summary>The post-paydown factor recorded on an effective principal-paydown corporate action.</summary>
    PrincipalPaydown,

    /// <summary>The scalar current factor in the terms, dated by its retained factor date.</summary>
    CurrentFactor,

    /// <summary>
    /// A recorded factor observation (review C3): the latest recorded observation for its effective date,
    /// so a restatement replaces the earlier value without a terms revision.
    /// </summary>
    Observation
}

/// <summary>One dated factor observation.</summary>
public sealed record SecurityFactorHistoryPoint(
    DateOnly AsOfDate,
    decimal Factor,
    SecurityFactorSource Source,
    Guid? CorpActId = null);

/// <summary>Lineage of the selected recorded observation, distinct from the factor effective date.</summary>
public sealed record SecurityFactorLineage(Guid ObservationId, string Source, string? EvidenceRef, DateTimeOffset RecordedAt);

/// <summary>Each candidate's signed difference from the selected factor, in factor units.</summary>
public sealed record SecurityFactorComparison(SecurityFactorHistoryPoint Point, decimal DifferenceFromSelected);

/// <summary>Same-date evidence including agreements. A single source cannot establish agreement.</summary>
public sealed record SecurityFactorReconciliation(
    DateOnly EffectiveDate,
    SecurityFactorHistoryPoint Selected,
    string Outcome,
    IReadOnlyList<SecurityFactorComparison> Candidates)
{
    public SecurityFactorLineage? Observation { get; init; }
}

/// <summary>Two sources that state different factors for the same date.</summary>
public sealed record SecurityFactorHistoryConflict(
    DateOnly AsOfDate,
    IReadOnlyList<SecurityFactorHistoryPoint> Points);

/// <summary>
/// Dated factor history for a factor-amortizing security: recorded factor observations, the declared
/// schedule, the factors observed from effective principal paydowns, and a dated scalar factor, in date
/// order. One point is kept per date; when sources disagree on a date a recorded observation wins (it
/// carries restatements, review C3), then the paydown, then the schedule, and the disagreement is listed
/// in <see cref="Conflicts"/>.
/// </summary>
public sealed record SecurityFactorHistoryDto(
    Guid SecurityId,
    IReadOnlyList<SecurityFactorHistoryPoint> Points,
    IReadOnlyList<SecurityFactorHistoryConflict> Conflicts)
{
    public IReadOnlyList<SecurityFactorReconciliation> Reconciliation { get; init; } = [];

    /// <summary>The factor in effect on <paramref name="asOf"/>: the latest point dated on or before it.</summary>
    public decimal? FactorAsOf(DateOnly asOf)
        => Points.LastOrDefault(point => point.AsOfDate <= asOf)?.Factor;
}

/// <summary>Builds <see cref="SecurityFactorHistoryDto"/> from resolved terms and corporate actions.</summary>
public static class SecurityFactorHistoryProjector
{
    public static SecurityFactorHistoryDto Build(
        Guid securityId,
        StructuredCashFlowTerms terms,
        DateOnly? currentFactorDate,
        IReadOnlyList<CorporateActionDto> actions,
        DateTimeOffset asOf,
        IReadOnlyList<(DateOnly EffectiveDate, decimal Factor)>? observations = null)
    {
        ArgumentNullException.ThrowIfNull(terms);
        ArgumentNullException.ThrowIfNull(actions);

        var candidates = new List<SecurityFactorHistoryPoint>();
        candidates.AddRange(terms.FactorSchedule.Select(static entry =>
            new SecurityFactorHistoryPoint(entry.AsOfDate, entry.Factor, SecurityFactorSource.TermsSchedule)));
        if (terms.CurrentFactor is { } scalar && currentFactorDate is { } scalarDate)
        {
            candidates.Add(new SecurityFactorHistoryPoint(scalarDate, scalar, SecurityFactorSource.CurrentFactor));
        }

        foreach (var action in CorporateActionEffectiveStateProjector.ProjectEffectiveActions(actions, asOf))
        {
            if (action.SecurityId == securityId
                && CorporateActionTerms.From(action) is PrincipalPaydownCorporateActionTerms { PostPaydownFactor: { } factor })
            {
                candidates.Add(new SecurityFactorHistoryPoint(
                    action.PayDate ?? action.ExDate, factor, SecurityFactorSource.PrincipalPaydown, action.CorpActId));
            }
        }

        if (observations is not null)
        {
            candidates.AddRange(observations.Select(static observation =>
                new SecurityFactorHistoryPoint(observation.EffectiveDate, observation.Factor, SecurityFactorSource.Observation)));
        }

        var points = new List<SecurityFactorHistoryPoint>();
        var conflicts = new List<SecurityFactorHistoryConflict>();
        var comparisons = new List<SecurityFactorReconciliation>();
        foreach (var day in candidates.GroupBy(static point => point.AsOfDate).OrderBy(static group => group.Key))
        {
            var ranked = day.OrderBy(static point => Rank(point.Source)).ThenBy(static point => point.CorpActId).ToArray();
            points.Add(ranked[0]);
            var differs = ranked.Any(point => point.Factor != ranked[0].Factor);
            var outcome = differs ? "Conflict" : ranked.Any(point => point.Source != ranked[0].Source) ? "Agreement" : "SingleSource";
            comparisons.Add(new(day.Key, ranked[0], outcome,
                ranked.Select(point => new SecurityFactorComparison(point, point.Factor - ranked[0].Factor)).ToArray()));
            if (differs)
            {
                conflicts.Add(new SecurityFactorHistoryConflict(day.Key, ranked));
            }
        }

        return new SecurityFactorHistoryDto(securityId, points, conflicts) { Reconciliation = comparisons };
    }

    private static int Rank(SecurityFactorSource source) => source switch
    {
        SecurityFactorSource.Observation => 0,
        SecurityFactorSource.PrincipalPaydown => 1,
        SecurityFactorSource.TermsSchedule => 2,
        _ => 3
    };
}
