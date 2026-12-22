using Meridian.Contracts.Integrity;

namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// Immutable issuer research inputs. DatasetId identifies content, not a mutable latest partition.
/// Acceptance time is filing-system evidence, not a certified dissemination timestamp.
/// </summary>
public sealed record EdgarResearchDataset(
    string DatasetId,
    EdgarFilerRecord Filer,
    IReadOnlyList<EdgarXbrlFact> Facts,
    DateTimeOffset FirstRetainedUtc);

/// <summary>Exact economic identity: no currency conversion, duration substitution or concept fallback.</summary>
public sealed record EdgarFundamentalRequest(
    string Taxonomy, string Concept, string Unit, DateOnly? StartDate, DateOnly EndDate, DateOnly AsOf);

public enum EdgarFundamentalStatus
{
    Available,
    IncompleteCoverage,
    NoAdmissibleFiling,
    MissingValue,
    ConflictingEvidence,
    InvalidRequest
}

public sealed record EdgarFundamentalObservation(
    EdgarFundamentalStatus Status, string DatasetId, string Cik, EdgarFundamentalRequest Request,
    EdgarXbrlFact? Fact = null, EdgarFilingSummary? Filing = null, string? Detail = null);

public enum EdgarFundamentalComparison
{
    GreaterThan,
    GreaterThanOrEqual,
    LessThan,
    LessThanOrEqual,
    Equal
}

/// <summary>The shape of a reported period: a fiscal year, a fiscal quarter, or a balance at one date.</summary>
public enum EdgarReportingPeriod
{
    /// <summary>A duration of 350 to 380 days, which covers 52- and 53-week fiscal years.</summary>
    Annual,

    /// <summary>A duration of 80 to 100 days.</summary>
    Quarterly,

    /// <summary>A balance at one date (no start date).</summary>
    Instant
}

public sealed record EdgarFundamentalPredicate(
    EdgarFundamentalRequest Request, EdgarFundamentalComparison Comparison, decimal Threshold);

public sealed record EdgarFundamentalPredicateResult(
    EdgarFundamentalObservation Observation, bool? Matches);

/// <summary>Conservative historical admission; same-day filings are excluded and missingness never becomes zero.</summary>
public static class EdgarFundamentalSelection
{
    public static EdgarFundamentalObservation Select(EdgarResearchDataset dataset, EdgarFundamentalRequest request)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        ArgumentNullException.ThrowIfNull(request);
        var cik = dataset.Filer.Cik;
        EdgarFundamentalObservation Result(EdgarFundamentalStatus status, string detail,
            EdgarXbrlFact? fact = null, EdgarFilingSummary? filing = null)
            => new(status, dataset.DatasetId, cik, request, fact, filing, detail);

        if (string.IsNullOrWhiteSpace(request.Taxonomy) || string.IsNullOrWhiteSpace(request.Concept) ||
            string.IsNullOrWhiteSpace(request.Unit) || request.EndDate > request.AsOf ||
            (request.StartDate is { } start && start > request.EndDate))
            return Result(EdgarFundamentalStatus.InvalidRequest, "An exact taxonomy, concept, unit and reporting period are required.");

        if (CoverageProblem(dataset) is { } coverage)
            return Result(EdgarFundamentalStatus.IncompleteCoverage, coverage);

        var groups = dataset.Filer.RecentFilings.GroupBy(f => f.AccessionNumber, StringComparer.Ordinal).ToArray();
        if (groups.Any(g => g.Count() != 1))
            return Result(EdgarFundamentalStatus.ConflictingEvidence, "Filing accession evidence is not unique.");

        var filings = groups.ToDictionary(g => g.Key, g => g.Single(), StringComparer.Ordinal);
        var candidates = new List<(EdgarXbrlFact Fact, EdgarFilingSummary Filing)>();
        var coverageGap = false;
        var cutoff = new DateTimeOffset(request.AsOf.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        foreach (var fact in dataset.Facts.Where(f =>
                     f.Taxonomy == request.Taxonomy && f.Concept == request.Concept &&
                     f.Unit == request.Unit && f.StartDate == request.StartDate && f.EndDate == request.EndDate))
        {
            if (fact.FiledDate is { } filed && filed >= request.AsOf)
                continue;

            if (fact.Cik != cik || fact.FiledDate is null || !EdgarIdentity.IsAccession(fact.AccessionNumber) ||
                !Sha256Digest.IsCanonical(fact.SourceSha256) || string.IsNullOrWhiteSpace(fact.SourceLocation) ||
                !filings.TryGetValue(fact.AccessionNumber!, out var filing) || filing.Cik != cik ||
                filing.FilingDate != fact.FiledDate || !string.Equals(filing.Form, fact.Form, StringComparison.Ordinal) ||
                !Sha256Digest.IsCanonical(filing.SourceSha256) || string.IsNullOrWhiteSpace(filing.SourceLocation))
            {
                coverageGap = true;
                continue;
            }

            if (filing.AcceptedAtUtc is { } accepted && accepted >= cutoff)
                continue;
            candidates.Add((fact, filing));
        }

        if (coverageGap)
            return Result(EdgarFundamentalStatus.IncompleteCoverage, "An otherwise eligible observation lacks matching filing or source evidence.");
        if (candidates.Count == 0)
            return Result(EdgarFundamentalStatus.NoAdmissibleFiling, "No matching filing predates the research date.");

        // Date-only evidence cannot safely order conflicting versions on the same filing date.
        var latestDate = candidates.Max(c => c.Fact.FiledDate);
        var latest = candidates.Where(c => c.Fact.FiledDate == latestDate).ToArray();
        // JSON spellings such as 70 and 70.0 represent the same numeric observation.
        var distinct = latest.Select(c => (c.Fact.NumericValue, Raw: c.Fact.NumericValue.HasValue ? null : c.Fact.RawValue))
            .Distinct().ToArray();
        if (distinct.Length != 1)
            return Result(EdgarFundamentalStatus.ConflictingEvidence, "The latest admissible filing date has conflicting observations.");

        var selected = latest.OrderBy(c => c.Filing.AccessionNumber, StringComparer.Ordinal).First();
        if (selected.Fact.NumericValue is null)
            return Result(EdgarFundamentalStatus.MissingValue, "The latest eligible observation has no numeric value.", selected.Fact, selected.Filing);

        return Result(EdgarFundamentalStatus.Available,
            "Filing-date admission excludes the research day; exact public dissemination time is not asserted.",
            selected.Fact, selected.Filing);
    }

    /// <summary>
    /// The latest reporting period of the requested shape for which a filing was made before
    /// <paramref name="asOf"/>, then selected exactly as <see cref="Select"/> does. When the latest
    /// period's evidence is incomplete or conflicting, that status is returned: an earlier period is
    /// never substituted for the one a later filing reported.
    /// </summary>
    public static EdgarFundamentalObservation SelectLatest(
        EdgarResearchDataset dataset, string taxonomy, string concept, string unit, EdgarReportingPeriod period, DateOnly asOf)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        var placeholder = new EdgarFundamentalRequest(taxonomy, concept, unit, null, asOf, asOf);
        EdgarFundamentalObservation Result(EdgarFundamentalStatus status, string detail, EdgarFundamentalRequest? request = null)
            => new(status, dataset.DatasetId, dataset.Filer.Cik, request ?? placeholder, Detail: detail);

        if (string.IsNullOrWhiteSpace(taxonomy) || string.IsNullOrWhiteSpace(concept) || string.IsNullOrWhiteSpace(unit) ||
            !Enum.IsDefined(period))
            return Result(EdgarFundamentalStatus.InvalidRequest, "An exact taxonomy, concept, unit and period shape are required.");
        if (CoverageProblem(dataset) is { } coverage)
            return Result(EdgarFundamentalStatus.IncompleteCoverage, coverage);

        var periods = PeriodsFiledBefore(dataset, taxonomy, concept, unit, period, asOf);
        if (periods.Length == 0)
            return Result(EdgarFundamentalStatus.NoAdmissibleFiling,
                $"No {Describe(period)} {taxonomy}:{concept} in {unit} was filed before {asOf:yyyy-MM-dd}.");

        var latestEnd = periods.Max(p => p.EndDate);
        var latest = periods.Where(p => p.EndDate == latestEnd).ToArray();
        if (latest.Length != 1)
            return Result(EdgarFundamentalStatus.ConflictingEvidence,
                $"{latest.Length} {Describe(period)} periods end on {latestEnd:yyyy-MM-dd}; which one to read is ambiguous.");

        return Select(dataset, new EdgarFundamentalRequest(taxonomy, concept, unit, latest[0].StartDate, latestEnd, asOf));
    }

    /// <summary>
    /// The period of the same shape that ended a year (350 to 380 days, which covers 52- and 53-week
    /// years) before the one <paramref name="latest"/> selected, admitted under the same research date
    /// and then selected exactly as <see cref="Select"/> does. The value is the one most recently filed
    /// before that date, so a prior year restated in a later filing is read as restated.
    /// </summary>
    public static EdgarFundamentalObservation SelectYearEarlier(
        EdgarResearchDataset dataset, EdgarFundamentalObservation latest, EdgarReportingPeriod period)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        ArgumentNullException.ThrowIfNull(latest);
        var request = latest.Request;
        EdgarFundamentalObservation Result(EdgarFundamentalStatus status, string detail)
            => new(status, dataset.DatasetId, dataset.Filer.Cik, request, Detail: detail);

        if (latest.Status != EdgarFundamentalStatus.Available || latest.DatasetId != dataset.DatasetId ||
            !Enum.IsDefined(period) || !HasShape(request.StartDate, request.EndDate, period))
            return Result(EdgarFundamentalStatus.InvalidRequest, "A year-earlier period needs an available observation of the same shape from the same dataset.");

        var candidates = PeriodsFiledBefore(dataset, request.Taxonomy, request.Concept, request.Unit, period, request.AsOf)
            .Where(p => request.EndDate.DayNumber - p.EndDate.DayNumber is >= 350 and <= 380)
            .ToArray();
        if (candidates.Length == 0)
            return Result(EdgarFundamentalStatus.NoAdmissibleFiling,
                $"No {Describe(period)} {request.Taxonomy}:{request.Concept} in {request.Unit} ending a year before {request.EndDate:yyyy-MM-dd} was filed before {request.AsOf:yyyy-MM-dd}.");
        if (candidates.Length != 1)
            return Result(EdgarFundamentalStatus.ConflictingEvidence,
                $"{candidates.Length} {Describe(period)} periods end about a year before {request.EndDate:yyyy-MM-dd}; which one to compare with is ambiguous.");

        return Select(dataset, request with { StartDate = candidates[0].StartDate, EndDate = candidates[0].EndDate });
    }

    private static (DateOnly? StartDate, DateOnly EndDate)[] PeriodsFiledBefore(
        EdgarResearchDataset dataset, string taxonomy, string concept, string unit, EdgarReportingPeriod period, DateOnly asOf) =>
        [
            .. dataset.Facts
                .Where(f => f.Taxonomy == taxonomy && f.Concept == concept && f.Unit == unit &&
                            f.FiledDate is { } filed && filed < asOf && f.EndDate is { } end && end <= asOf &&
                            HasShape(f.StartDate, end, period))
                .Select(f => (f.StartDate, EndDate: f.EndDate!.Value))
                .Distinct()
        ];

    /// <summary>True when a fact's period has the requested shape.</summary>
    public static bool HasShape(DateOnly? start, DateOnly end, EdgarReportingPeriod period)
    {
        if (period == EdgarReportingPeriod.Instant)
            return start is null;
        if (start is not { } from || from > end)
            return false;
        var days = end.DayNumber - from.DayNumber + 1;
        return period == EdgarReportingPeriod.Annual ? days is >= 350 and <= 380 : days is >= 80 and <= 100;
    }

    private static string Describe(EdgarReportingPeriod period) => period switch
    {
        EdgarReportingPeriod.Annual => "annual",
        EdgarReportingPeriod.Quarterly => "quarterly",
        _ => "point-in-time"
    };

    private static string? CoverageProblem(EdgarResearchDataset dataset) =>
        !dataset.Filer.HistoricalFilesComplete || EdgarIdentity.NormalizeCik(dataset.Filer.Cik) != dataset.Filer.Cik ||
        !Sha256Digest.IsCanonical(dataset.Filer.SourceSha256)
            ? "The referenced historical filing population was not verified."
            : null;

    public static EdgarFundamentalPredicateResult Evaluate(EdgarResearchDataset dataset, EdgarFundamentalPredicate predicate)
    {
        var observation = Select(dataset, predicate.Request);
        if (observation.Status != EdgarFundamentalStatus.Available || observation.Fact?.NumericValue is not decimal value)
            return new(observation, null);

        bool? matches = predicate.Comparison switch
        {
            EdgarFundamentalComparison.GreaterThan => value > predicate.Threshold,
            EdgarFundamentalComparison.GreaterThanOrEqual => value >= predicate.Threshold,
            EdgarFundamentalComparison.LessThan => value < predicate.Threshold,
            EdgarFundamentalComparison.LessThanOrEqual => value <= predicate.Threshold,
            EdgarFundamentalComparison.Equal => value == predicate.Threshold,
            _ => null
        };
        return new(observation, matches);
    }
}
