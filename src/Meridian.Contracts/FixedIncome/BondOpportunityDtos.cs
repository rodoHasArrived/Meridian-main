using System.Text.Json.Serialization;

namespace Meridian.Contracts.FixedIncome;

/// <summary>
/// A figure a priced bond screen can filter or order on. All are calculated by the bond workflow
/// from one retained quote except <see cref="QuotedCleanPrice"/>, which is the quote itself.
/// Rates and spreads are annual fractions (0.05 is 5%).
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<BondOpportunityMetric>))]
public enum BondOpportunityMetric
{
    /// <summary>Annual effective yield of the projected cash flows to maturity.</summary>
    Yield,

    /// <summary>The lowest of the yield to maturity and every retained issuer-call yield.</summary>
    YieldToWorst,

    /// <summary><see cref="YieldToWorst"/> less the researcher's own funding rate in the same currency.</summary>
    YieldOverFunding,

    /// <summary>Continuous spread over the retained discount curve that reproduces the quote.</summary>
    SpreadToCurve,

    /// <summary>Rate duration in years, from the retained discount curve.</summary>
    Duration,

    /// <summary>The retained clean price per 100 of current face, as quoted.</summary>
    QuotedCleanPrice
}

[JsonConverter(typeof(JsonStringEnumConverter<BondOpportunityOutcome>))]
public enum BondOpportunityOutcome { Met, NotMet, Unknown }

/// <summary>How one bond stands. A missing figure is never a failed or a zero one.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BondOpportunityStatus>))]
public enum BondOpportunityStatus
{
    /// <summary>Meets every criterion on every eligible quote.</summary>
    Qualifies,

    /// <summary>Fails a criterion on every eligible quote.</summary>
    DoesNotQualify,

    /// <summary>Meets the criteria on one eligible quote and fails on another. Meridian does not choose.</summary>
    DependsOnQuote,

    /// <summary>Priced, but a figure a criterion needs is unavailable.</summary>
    Incomplete,

    /// <summary>No retained quote is eligible, so nothing is known about its yield.</summary>
    NotPriced
}

[JsonConverter(typeof(JsonStringEnumConverter<BondOpportunityMissingData>))]
public enum BondOpportunityMissingData
{
    /// <summary>A bond whose standing is not established stays off the shortlist, and stays listed.</summary>
    Exclude,

    /// <summary>It is shortlisted, marked unverified and unranked.</summary>
    KeepAsUnverified
}

[JsonConverter(typeof(JsonStringEnumConverter<BondOpportunityOrder>))]
public enum BondOpportunityOrder { HighestFirst, LowestFirst }

/// <summary>An inclusive range on one figure; at least one bound is required.</summary>
public sealed record BondOpportunityCriterion([property: JsonRequired] BondOpportunityMetric Metric,
    decimal? Minimum = null, decimal? Maximum = null);

/// <summary>
/// Which retained quotes may price a bond. Only a provider's latest quote of each accepted
/// category is read, and only when it is at most <see cref="MaxAgeDays"/> old.
/// </summary>
public sealed record BondOpportunityQuoteRule(IReadOnlyList<BondQuoteCategory> Categories, int MaxAgeDays = 7,
    string? ProviderId = null);

/// <summary>The researcher's own funding assumption: an annual effective fraction in one currency.</summary>
public sealed record BondOpportunityFunding(decimal AnnualEffectiveRate, string Currency);

/// <summary>
/// A bounded declarative screen: the existing reference-term filters, then retained prices at one
/// common settlement date. <see cref="Terms"/> carries both cutoffs and never a cursor.
/// </summary>
public sealed record BondOpportunityRequest(BondScreeningQuery Terms, DateOnly SettlementDate,
    BondOpportunityQuoteRule Quotes, IReadOnlyList<BondOpportunityCriterion>? Criteria = null,
    BondOpportunityMetric RankBy = BondOpportunityMetric.YieldToWorst,
    BondOpportunityOrder Order = BondOpportunityOrder.HighestFirst,
    BondOpportunityMissingData MissingData = BondOpportunityMissingData.Exclude,
    BondOpportunityFunding? Funding = null, IReadOnlyList<string>? ExcludedIssuers = null);

public sealed record BondOpportunityMetricValue(BondOpportunityMetric Metric, decimal? Value, string? Reason = null);

public sealed record BondOpportunityCriterionResult(BondOpportunityCriterion Criterion,
    BondOpportunityOutcome Outcome, decimal? Value, string? Reason = null);

/// <summary>One eligible quote and everything calculated from it.</summary>
public sealed record BondOpportunityReading(BondMarketObservationDto Quote, DateTimeOffset QuotedAtUtc,
    string? YieldBasis, IReadOnlyList<BondOpportunityMetricValue> Metrics,
    IReadOnlyList<BondOpportunityCriterionResult> Criteria, BondOpportunityOutcome Outcome,
    IReadOnlyList<BondCalculationInput> Inputs);

/// <summary>
/// Position among shortlisted bonds of one <see cref="Group"/> (currency and cash-flow basis).
/// Bonds in different groups are never ordered against each other; ties share a position.
/// </summary>
public sealed record BondOpportunityRank(string? Group, int? Position, int? OutOf, decimal? Value, string? Reason);

public sealed record BondOpportunityRating(string Agency, string Rating, string SourceName, DateOnly EconomicDate);

public sealed record BondOpportunityRow(Guid SecurityId, string DisplayName, string PrimaryIdentifier,
    string? IssuerName, string Currency, DateOnly? MaturityDate, string? CouponKind, bool? IsCallable,
    long TermsVersion, IReadOnlyList<BondOpportunityRating> Ratings, BondOpportunityStatus Status,
    string? StatusReason, bool Shortlisted, IReadOnlyList<string> Restrictions, BondOpportunityRank Rank,
    IReadOnlyList<BondOpportunityReading> Readings);

/// <summary>How many bonds share one standing and cause, so gaps in coverage are visible at a glance.</summary>
public sealed record BondOpportunityCoverage(BondOpportunityStatus Status, string Cause, int Bonds);

/// <summary>
/// A complete evaluation of every bond the reference terms matched. An evaluation that cannot be
/// completed is refused; it is never returned short. <see cref="TermsGaps"/> names bonds left out
/// because the evidence a reference filter needs is missing.
/// </summary>
public sealed record BondOpportunityResult(string ModelVersion, BondOpportunityRequest Request,
    DateTimeOffset EconomicAsOf, IReadOnlyList<BondOpportunityRow> Rows,
    IReadOnlyList<BondOpportunityCoverage> Coverage, IReadOnlyList<BondScreeningGap> TermsGaps,
    IReadOnlyList<string> Limitations, string ContentSha256);

/// <summary>
/// Retains the evaluation the researcher reviewed. The server repeats the calculation and refuses
/// when it no longer produces <see cref="ExpectedContentSha256"/>.
/// </summary>
public sealed record BondOpportunityStudySaveRequest(string Name, BondOpportunityRequest Request,
    string ExpectedContentSha256);

/// <summary>An immutable retained evaluation: its criteria, members, quotes and figures.</summary>
public sealed record BondOpportunityStudy(Guid StudyId, string Name, DateTimeOffset SavedAtUtc, string SavedBy,
    BondOpportunityResult Result);

public sealed record BondOpportunityStudySummary(Guid StudyId, string Name, DateTimeOffset SavedAtUtc,
    string SavedBy, DateOnly AsOf, int Bonds, int Shortlisted)
{
    /// <summary>Rechecked every weekday by the server.</summary>
    public bool Monitored { get; init; }

    /// <summary>Scheduled rechecks with a change or a failure that nobody has marked reviewed.</summary>
    public int RunsAwaitingReview { get; init; }
}

/// <summary><see cref="UnreadableStudies"/> counts retained studies and schedules that failed verification.</summary>
public sealed record BondOpportunityStudyList(IReadOnlyList<BondOpportunityStudySummary> Studies, int UnreadableStudies);

/// <summary>New dates for the criteria of a retained study. Nothing else can be changed.</summary>
public sealed record BondOpportunityRecheckRequest(DateOnly AsOf, DateTimeOffset KnownAtUtc, DateOnly SettlementDate);

public sealed record BondOpportunityChange(Guid SecurityId, string DisplayName, IReadOnlyList<string> Reasons);

/// <summary>
/// What changed since a study was retained. <see cref="Unresolved"/> bonds were shortlisted and can
/// no longer be judged; that is not the same as failing. The retained study is unchanged.
/// </summary>
public sealed record BondOpportunityRecheck(BondOpportunityStudySummary Study, BondOpportunityResult Result,
    IReadOnlyList<BondOpportunityChange> Joined, IReadOnlyList<BondOpportunityChange> Left,
    IReadOnlyList<BondOpportunityChange> Unresolved);

public interface IBondOpportunityService
{
    Task<BondOpportunityResult> ScreenAsync(string tenantId, BondOpportunityRequest request, CancellationToken ct = default);

    Task<BondOpportunityRecheck> RecheckAsync(string tenantId, BondOpportunityStudy study,
        BondOpportunityRecheckRequest request, CancellationToken ct = default);
}

/// <summary>Write-once studies, separated by tenant and company.</summary>
public interface IBondOpportunityStudyStore
{
    Task RetainAsync(string tenantId, string companyId, BondOpportunityStudy study, CancellationToken ct = default);

    Task<BondOpportunityStudy?> GetAsync(string tenantId, string companyId, Guid studyId, CancellationToken ct = default);

    Task<BondOpportunityStudyList> ListAsync(string tenantId, string companyId, CancellationToken ct = default);
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(BondOpportunityStudy))]
[JsonSerializable(typeof(BondOpportunityResult))]
public partial class BondOpportunityJsonContext : JsonSerializerContext;
