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

        if (!dataset.Filer.HistoricalFilesComplete || EdgarIdentity.NormalizeCik(cik) != cik ||
            !Sha256Digest.IsCanonical(dataset.Filer.SourceSha256))
            return Result(EdgarFundamentalStatus.IncompleteCoverage, "The referenced historical filing population was not verified.");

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
